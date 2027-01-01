using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Router.Host.Plugins.Magpie;

internal sealed record MagpieModelFilter(string[] Models, bool NoModels)
{
    internal static readonly MagpieModelFilter All = new([], false);

    internal bool Allows(string model)
    {
        if (NoModels) return false;
        return Models.Length == 0 || Models.Contains(model, StringComparer.Ordinal);
    }
}

internal sealed class MagpieModelFilterStore
{
    private const int MaxFileBytes = 1024 * 1024;
    private const int MaxRequestBytes = 256 * 1024;
    private const int MaxProvidersPerPlugin = 128;
    private const int MaxModelsPerProvider = 2000;
    private const int MaxModelIdLength = 256;
    private const int MaxProviderLength = 100;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _directory;
    private readonly string _path;
    private readonly SemaphoreSlim _gate;
    private Dictionary<(string PluginKey, string Provider), MagpieModelFilter>? _filters;

    internal MagpieModelFilterStore(string directory)
    {
        _directory = directory;
        _path = Path.Combine(directory, "model-filters.json");
        _gate = Gates.GetOrAdd(Path.GetFullPath(directory), _ => new SemaphoreSlim(1, 1));
    }

    internal async Task<MagpieModelFilter> GetAsync(string pluginKey, string provider, CancellationToken token)
    {
        ValidateKey(pluginKey, provider);
        await _gate.WaitAsync(token);
        try
        {
            await EnsureLoadedAsync(token);
            return _filters!.TryGetValue((pluginKey, provider), out var filter) ? filter : MagpieModelFilter.All;
        }
        finally { _gate.Release(); }
    }

    internal async Task<JsonObject> SnapshotAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await EnsureLoadedAsync(token);
            return ToJson(_filters!);
        }
        finally { _gate.Release(); }
    }

    internal async Task<MagpieModelFilter> SetAsync(string pluginKey, string provider,
        IEnumerable<string>? models, bool noModels, CancellationToken token)
    {
        ValidateKey(pluginKey, provider);
        var normalized = NormalizeModels(models, noModels);
        var filter = new MagpieModelFilter(normalized, noModels);
        await _gate.WaitAsync(token);
        try
        {
            await EnsureLoadedAsync(token);
            var key = (pluginKey, provider);
            _filters!.TryGetValue(key, out var previous);
            _filters[key] = filter;
            try
            {
                await WriteAsync(_filters, token);
            }
            catch
            {
                if (previous is null) _filters.Remove(key);
                else _filters[key] = previous;
                throw;
            }
            return filter;
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureLoadedAsync(CancellationToken token)
    {
        if (_filters is not null) return;
        _filters = await ReadAsync(token);
    }

    private async Task<Dictionary<(string PluginKey, string Provider), MagpieModelFilter>> ReadAsync(CancellationToken token)
    {
        var result = new Dictionary<(string PluginKey, string Provider), MagpieModelFilter>();
        if (!File.Exists(_path)) return result;
        if (new FileInfo(_path).Length > MaxFileBytes)
            throw new InvalidDataException("Magpie 模型范围文件过大。");
        try
        {
            var root = JsonNode.Parse(await File.ReadAllTextAsync(_path, token)) as JsonObject
                ?? throw new InvalidDataException("Magpie 模型范围文件必须是 JSON 对象。");
            foreach (var (pluginKey, pluginNode) in root)
            {
                if (!PluginCatalog.SafePluginKey(pluginKey) || pluginNode is not JsonObject providers ||
                    providers.Count > MaxProvidersPerPlugin)
                    throw new InvalidDataException("Magpie 模型范围文件包含无效的插件配置。");
                foreach (var (provider, filterNode) in providers)
                {
                    ValidateProvider(provider);
                    var filter = ParseFilter(filterNode);
                    if (!result.TryAdd((pluginKey, provider), filter))
                        throw new InvalidDataException("Magpie 模型范围文件包含重复配置。");
                }
            }
            return result;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Magpie 模型范围文件 JSON 无效。", exception);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("Magpie 模型范围文件包含无效配置。", exception);
        }
    }

    private static MagpieModelFilter ParseFilter(JsonNode? node)
    {
        if (node is not JsonObject entry || entry.Count != 2 ||
            !entry.TryGetPropertyValue("models", out var modelsNode) ||
            !entry.TryGetPropertyValue("noModels", out var noModelsNode) ||
            modelsNode is not JsonArray modelsArray ||
            noModelsNode is not JsonValue noModelsValue ||
            !noModelsValue.TryGetValue<bool>(out var noModels))
            throw new InvalidDataException("Magpie 模型范围配置格式无效。");
        var models = new List<string>(modelsArray.Count);
        foreach (var item in modelsArray)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var model))
                throw new InvalidDataException("Magpie 模型范围包含无效模型标识。");
            models.Add(model);
        }
        return new MagpieModelFilter(NormalizeModels(models, noModels), noModels);
    }

    private static string[] NormalizeModels(IEnumerable<string>? models, bool noModels)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in models ?? [])
        {
            if (string.IsNullOrWhiteSpace(model) || model.Length > MaxModelIdLength ||
                model.Any(char.IsControl))
                throw new ArgumentException("模型标识长度或字符无效。");
            if (!seen.Add(model)) throw new ArgumentException("模型标识不能重复。");
            result.Add(model);
            if (result.Count > MaxModelsPerProvider)
                throw new ArgumentException("单个订阅平台最多选择 2000 个模型。");
        }
        if (noModels && result.Count > 0)
            throw new ArgumentException("“不输出模型”不能同时指定模型列表。");
        var bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(result));
        if (bytes > MaxRequestBytes) throw new ArgumentException("模型范围配置过大。");
        return result.ToArray();
    }

    private static void ValidateKey(string pluginKey, string provider)
    {
        if (!PluginCatalog.SafePluginKey(pluginKey))
            throw new ArgumentException("非法的插件标识。");
        ValidateProvider(provider);
    }

    private static void ValidateProvider(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider) || provider.Length > MaxProviderLength ||
            provider.Any(char.IsControl))
            throw new ArgumentException("非法的 Magpie 提供方标识。");
    }

    private static JsonObject ToJson(
        IReadOnlyDictionary<(string PluginKey, string Provider), MagpieModelFilter> filters)
    {
        var root = new JsonObject();
        foreach (var group in filters.GroupBy(item => item.Key.PluginKey)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var providers = new JsonObject();
            foreach (var item in group.OrderBy(item => item.Key.Provider, StringComparer.Ordinal))
            {
                var models = new JsonArray();
                foreach (var model in item.Value.Models) models.Add(model);
                providers[item.Key.Provider] = new JsonObject
                {
                    ["models"] = models,
                    ["noModels"] = item.Value.NoModels
                };
            }
            root[group.Key] = providers;
        }
        return root;
    }

    private async Task WriteAsync(
        IReadOnlyDictionary<(string PluginKey, string Provider), MagpieModelFilter> filters,
        CancellationToken token)
    {
        Directory.CreateDirectory(_directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var text = ToJson(filters).ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        if (Encoding.UTF8.GetByteCount(text) > MaxFileBytes)
            throw new ArgumentException("Magpie 模型范围文件过大。");
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), token);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
