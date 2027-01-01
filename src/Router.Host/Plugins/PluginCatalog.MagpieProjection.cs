using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Router.Contracts.Domain;
using Router.Contracts.Host;
using Router.Host.Plugins.Magpie;

namespace Router.Host.Plugins;

public sealed partial class PluginCatalog
{
    private const int MaxPluginOptionsBytes = 16 * 1024;
    private readonly SemaphoreSlim _projectionGate = new(1, 1);
    private readonly ConcurrentDictionary<string, long> _optionWrites = new(StringComparer.OrdinalIgnoreCase);
    private MagpieModelFilterStore? _magpieModelFilters;
    private string? _magpieAddress;

    private string MagpieDataRoot => Path.Combine(_pluginRoot, ".magpie");
    private MagpieModelFilterStore MagpieModelFilters => _magpieModelFilters ??= new(MagpieDataRoot);
    private string MagpieOptionsPath => Path.Combine(MagpieDataRoot, "plugin-options.json");
    private string MagpiePluginsPath => Path.Combine(MagpieDataRoot, "plugins.json");
    private string MagpieAuthPath => Path.Combine(MagpieDataRoot, "plugin-auth.json");
    private string MagpieAuthBackupPath => MagpieAuthPath + ".bak";
    private string MagpieAuthKeysPath => Path.Combine(MagpieDataRoot, "plugin-auth-keys.json");

    internal void SetMagpieAddress(string? address) => _magpieAddress = address;

    private static JsonObject MergeOptions(JsonObject? defaults, JsonObject? stored)
    {
        var merged = defaults?.DeepClone().AsObject() ?? new JsonObject();
        if (stored is null) return merged;
        foreach (var (key, value) in stored) merged[key] = value?.DeepClone();
        return merged;
    }

    internal static bool IsMagpiePackageDirectory(string root) =>
        File.Exists(Path.Combine(root, "package.json")) &&
        !File.Exists(Path.Combine(root, "plugin.json")) &&
        !Directory.EnumerateFiles(root, "*.dll").Any();

    internal bool HasInstalledMagpiePackage(string pluginKey) =>
        SafePluginKey(pluginKey) && IsMagpiePackageDirectory(Path.Combine(_pluginRoot, pluginKey));

    private async Task<JsonObject> ReadStoredPluginOptionsAsync(CancellationToken token)
    {
        if (!File.Exists(MagpieOptionsPath)) return new JsonObject();
        try
        {
            if (new FileInfo(MagpieOptionsPath).Length > 512 * 1024) throw new InvalidDataException();
            return JsonNode.Parse(await File.ReadAllTextAsync(MagpieOptionsPath, token)) as JsonObject ?? new JsonObject();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            logger.LogWarning(e, "failed to read Magpie plugin options");
            return new JsonObject();
        }
    }

    private JsonObject ReadStoredPluginOptions()
    {
        if (!File.Exists(MagpieOptionsPath)) return new JsonObject();
        try
        {
            if (new FileInfo(MagpieOptionsPath).Length > 512 * 1024) return new JsonObject();
            return JsonNode.Parse(File.ReadAllText(MagpieOptionsPath)) as JsonObject ?? new JsonObject();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(e, "failed to read Magpie plugin options");
            return new JsonObject();
        }
    }

    private async Task<JsonObject> ReadJsonObjectAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            if (new FileInfo(path).Length > 512 * 1024) return new JsonObject();
            return JsonNode.Parse(await File.ReadAllTextAsync(path, token)) as JsonObject ?? new JsonObject();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(e, "failed to read Magpie data file path={Path}", path);
            return new JsonObject();
        }
    }

    private async Task<HashSet<string>> ReadProjectedAuthKeysAsync(CancellationToken token)
    {
        if (!File.Exists(MagpieAuthKeysPath)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (JsonNode.Parse(await File.ReadAllTextAsync(MagpieAuthKeysPath, token)) is not JsonArray keys)
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return keys.Select(item => item?.ToString() ?? "").Where(key => key.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(e, "failed to read Magpie projected auth keys");
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static async Task WriteAtomicAsync(string path, string content, UnixFileMode? mode, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, content, new UTF8Encoding(false), token);
            if (mode is { } permissions && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, permissions);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private HashSet<string> ActiveMagpieKeys()
    {
        var active = _plugins.Values
            .Where(plugin => plugin.Descriptor.State == "Active" && plugin.Descriptor.Runtime is "magpie" or "magpie-page")
            .Select(plugin => plugin.Descriptor.PluginKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return active;
    }

    /// <summary>把已安装 Magpie 包的启停与选项、以及数据库中的 Magpie 授权投影为插件可读文件。</summary>
    private async Task WriteMagpieProjectionAsync(IReadOnlySet<string>? activeOverride, CancellationToken token)
    {
        await _projectionGate.WaitAsync(token);
        try
        {
            var active = activeOverride ?? ActiveMagpieKeys();
            var installed = new List<(string Key, string Spec, JsonObject Defaults, bool Off)>();
            if (Directory.Exists(_pluginRoot))
            {
                foreach (var directory in Directory.EnumerateDirectories(_pluginRoot))
                {
                    var key = Path.GetFileName(directory);
                    if (key.StartsWith('.') || !SafePluginKey(key) || !IsMagpiePackageDirectory(directory)) continue;
                    JsonObject manifest;
                    try { manifest = PluginReleaseService.ReadMagpieManifest(directory); }
                    catch (InvalidDataException) { continue; }
                    var spec = manifest["name"]?.ToString() ?? key;
                    var defaults = manifest["magpie"]?["options"] as JsonObject ?? new JsonObject();
                    var disabled = File.Exists(Path.Combine(DisabledPluginRoot, key + ".disabled"));
                    var on = active.Contains(key) && (activeOverride is not null || !disabled);
                    installed.Add((key, spec, defaults, !on));
                }
            }
            var stored = await ReadStoredPluginOptionsAsync(token);
            var rows = new JsonArray();
            foreach (var item in installed.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
            {
                var options = MergeOptions(item.Defaults, stored[item.Key] as JsonObject);
                options.Remove("dashboardUrl");
                rows.Add(new JsonObject
                {
                    ["spec"] = item.Spec,
                    ["off"] = item.Off,
                    ["options"] = options
                });
            }
            var projection = new JsonObject
            {
                ["plugins"] = rows,
                ["config"] = new JsonObject(),
                ["prefer"] = new JsonObject()
            };
            Directory.CreateDirectory(MagpieDataRoot);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(MagpieDataRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await WriteAtomicAsync(MagpiePluginsPath, projection.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
                UnixFileMode.UserRead | UnixFileMode.UserWrite, token);
            var gatewayPath = Path.Combine(MagpieDataRoot, "gateway.json");
            if (!string.IsNullOrWhiteSpace(_magpieAddress))
            {
                var gateway = new JsonObject { ["addr"] = _magpieAddress }.ToJsonString();
                await WriteAtomicAsync(gatewayPath, gateway, UnixFileMode.UserRead | UnixFileMode.UserWrite, token);
            }
            else if (File.Exists(gatewayPath))
            {
                File.Delete(gatewayPath);
            }
            if (_accounts is null) return;

            var auth = new JsonObject();
            var projectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var page = 1; ; page++)
            {
                var result = await _accounts.QueryAsync(new AccountQuery(Page: page, PageSize: 100), token);
                foreach (var account in result.Items)
                    if (account.Credential is MagpieCredential credential)
                    {
                        var key = MagpieAccounts.Key(account.Platform, account.Id);
                        auth[key] = JsonNode.Parse(credential.Auth.GetRawText());
                        projectedKeys.Add(key);
                    }
                if (page >= result.TotalPages) break;
            }
            // 保留外部写入的授权；只清理此前由数据库投影、现已删除或停用的条目。
            var existing = await ReadJsonObjectAsync(MagpieAuthPath, token);
            var prior = await ReadProjectedAuthKeysAsync(token);
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, value) in auth)
                if (ProjectedAccountIdentity(key, value) is { } identity) identities.Add(identity);
            foreach (var (key, value) in existing)
                if (!prior.Contains(key) && !projectedKeys.Contains(key) && value is not null)
                {
                    // 旧版本的单账号 key（如 workbuddy）与新的 workbuddy#<id> 指向同一 UID 时，
                    // 不能继续当作外部账号保留，否则插件会把同一个账号显示两次。
                    if (ProjectedAccountIdentity(key, value) is { } identity && !identities.Add(identity)) continue;
                    auth[key] = value.DeepClone();
                }
            if (existing.Count > 0 && !File.Exists(MagpieAuthBackupPath))
                await WriteAtomicAsync(MagpieAuthBackupPath, existing.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
                    UnixFileMode.UserRead | UnixFileMode.UserWrite, token);
            await WriteAtomicAsync(MagpieAuthPath, auth.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
                UnixFileMode.UserRead | UnixFileMode.UserWrite, token);
            var keysArray = new JsonArray();
            foreach (var key in projectedKeys.OrderBy(item => item, StringComparer.Ordinal)) keysArray.Add(key);
            await WriteAtomicAsync(MagpieAuthKeysPath, keysArray.ToJsonString() + "\n",
                UnixFileMode.UserRead | UnixFileMode.UserWrite, token);
        }
        finally { _projectionGate.Release(); }
    }

    private JsonObject ReadInstalledPluginDefaults(string pluginKey)
    {
        var directory = Path.Combine(_pluginRoot, pluginKey);
        if (!Directory.Exists(directory) && _plugins.TryGetValue(pluginKey, out var plugin)) directory = plugin.Descriptor.DirectoryPath;
        if (!Directory.Exists(directory)) return new JsonObject();
        try
        {
            var manifest = PluginReleaseService.ReadMagpieManifest(directory);
            return manifest["magpie"]?["options"] as JsonObject ?? new JsonObject();
        }
        catch (InvalidDataException) { return new JsonObject(); }
    }

    private static string? ProjectedAccountIdentity(string key, JsonNode? value)
    {
        if (value is not JsonObject entry) return null;
        var provider = key.Split('#', 2)[0];
        var uid = entry["uid"]?.ToString()?.Trim();
        if (!string.IsNullOrEmpty(uid)) return provider + "\0uid\0" + uid;
        var userId = entry["userId"]?.ToString()?.Trim();
        if (!string.IsNullOrEmpty(userId)) return provider + "\0userId\0" + userId;
        var token = (entry["refresh"] ?? entry["access"])?.ToString();
        return string.IsNullOrEmpty(token) ? null : provider + "\0token\0" + token;
    }

    internal JsonObject GetMagpiePluginOptions(string pluginKey)
    {
        var stored = ReadStoredPluginOptions()[pluginKey] as JsonObject;
        var options = MergeOptions(ReadInstalledPluginDefaults(pluginKey), stored);
        options.Remove("dashboardUrl");
        return options;
    }

    internal async Task<JsonObject> SaveMagpiePluginOptionsAsync(string pluginKey, JsonObject options, CancellationToken token)
    {
        if (!SafePluginKey(pluginKey)) throw new ArgumentException("非法的插件标识。");
        if (options is null) throw new ArgumentException("插件选项必须是 JSON 对象。");
        var normalized = options.DeepClone().AsObject();
        normalized.Remove("dashboardUrl");
        var text = normalized.ToJsonString();
        if (Encoding.UTF8.GetByteCount(text) > MaxPluginOptionsBytes) throw new InvalidDataException("插件选项过大。");
        var directory = Path.Combine(_pluginRoot, pluginKey);
        if (!Directory.Exists(directory)) throw new KeyNotFoundException("插件未安装。");
        var now = Environment.TickCount64;
        if (_optionWrites.TryGetValue(pluginKey, out var last) && now - last < 1000)
            throw new InvalidOperationException("偏好设置每秒只能保存一次。");
        _optionWrites[pluginKey] = now;

        string? previousStored = null;
        await EnterCatalogAsync(token);
        try
        {
            var stored = await ReadStoredPluginOptionsAsync(token);
            previousStored = stored.ToJsonString();
            stored[pluginKey] = normalized.DeepClone();
            await WriteAtomicAsync(MagpieOptionsPath, stored.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
                UnixFileMode.UserRead | UnixFileMode.UserWrite, token);
            await WriteMagpieProjectionAsync(null, token);
        }
        finally { _reloadLock.Release(); }

        if (_plugins.TryGetValue(pluginKey, out var plugin) && plugin.Descriptor.State == "Active" &&
            plugin.Descriptor.Runtime is "magpie" or "magpie-page")
        {
            var results = await ReloadWithResultsAsync(pluginKey, token);
            if ((results.Count > 0 ? results[0] : null) is { Outcome: "failed" } failed)
            {
                await EnterCatalogAsync(CancellationToken.None);
                try
                {
                    if (previousStored is not null)
                        await WriteAtomicAsync(MagpieOptionsPath, previousStored, UnixFileMode.UserRead | UnixFileMode.UserWrite, CancellationToken.None);
                    await WriteMagpieProjectionAsync(null, CancellationToken.None);
                }
                finally { _reloadLock.Release(); }
                throw new InvalidOperationException(failed.Reason ?? "插件选项已保存，但重新加载失败。");
            }
        }
        return GetMagpiePluginOptions(pluginKey);
    }
}
