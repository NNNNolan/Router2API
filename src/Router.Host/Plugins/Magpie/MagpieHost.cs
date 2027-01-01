using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Router.Host.Plugins.Magpie;

internal sealed record MagpiePackage(string Key, string Spec, string Target, JsonObject Options, string? Gateway);

internal sealed record MagpieLoadedPackage(string Key, string Spec, string Target, string[] Provides,
    JsonArray Tools, JsonArray Searches);

/// <summary>一个已启用的包集合对应一个 Bun 进程。进程意外退出时仅在下一次调用前重新初始化。</summary>
internal sealed class MagpieHost(
    string data,
    IReadOnlyList<MagpiePackage> packages,
    string bun,
    ILogger logger,
    string? address = null,
    Func<CancellationToken, Task>? onAccountsChanged = null) : IAsyncDisposable
{
    private readonly IReadOnlyList<MagpiePackage> _packages = packages;
    private readonly SemaphoreSlim _start = new(1, 1);
    private readonly SemaphoreSlim _list = new(1, 1);
    private PluginHostClient? _client;
    private string OptionsPath => Path.Combine(data, "provider-options.json");
    private JsonObject _options = new();
    private bool _restoreOptions;
    private JsonArray? _providers;
    private long _invalidated;
    private long _listed;
    private DateTimeOffset _expires;
    private DateTimeOffset _nextStart;
    private bool _disposed;
    internal Dictionary<string, string[]> Platforms { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, MagpieLoadedPackage> LoadedPackages { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> DisplayNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal SemaphoreSlim SignIn { get; } = new(1, 1);
    internal MagpieAccounts Accounts { get; } = new(data, logger, onAccountsChanged);
    internal string Generation { get; private set; } = "";
    internal bool HasGateway => _packages.Any(package => package.Gateway is not null);

    public async Task<PluginHostClient> ClientAsync(CancellationToken token)
    {
        await _start.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is { Alive: true })
            {
                if (_restoreOptions)
                {
                    await SendOptionsAsync(_client, _options, token);
                    _restoreOptions = false;
                }
                return _client;
            }
            if (DateTimeOffset.UtcNow < _nextStart) throw new PluginHostException("Magpie 正在等待重启。");
            _nextStart = DateTimeOffset.UtcNow.AddSeconds(3);
            if (_client is not null) await _client.DisposeAsync();
            _client = await StartAsync(token);
            _restoreOptions = false;
            Generation = Guid.NewGuid().ToString("N");
            Interlocked.Increment(ref _invalidated);
            return _client;
        }
        finally { _start.Release(); }
    }

    private async Task<PluginHostClient> StartAsync(CancellationToken token)
    {
        var runtime = Path.Combine(AppContext.BaseDirectory, "MagpieRuntime");
        Directory.CreateDirectory(data);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(data, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var env = BuildEnvironment(data, address);
        PluginHostClient client;
        try
        {
            client = PluginHostClient.Start(bun, Path.Combine(runtime, "host.js"), data, env,
                evt => { if (evt["event"]?.ToString() == "auth") Interlocked.Increment(ref _invalidated); },
                _ => logger.LogDebug("Magpie runtime produced diagnostic output (redacted)"));
        }
        catch (Win32Exception e)
        {
            throw new InvalidOperationException("无法启动 Bun，请在配置中心检查 Magpie 的可执行文件路径和权限。", e);
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var items = new JsonArray();
            foreach (var package in _packages)
            {
                var item = new JsonObject
                {
                    ["spec"] = package.Spec,
                    ["target"] = package.Target,
                    ["options"] = package.Options.DeepClone()
                };
                if (package.Gateway is not null) item["gateway"] = package.Gateway;
                items.Add(item);
            }
            if (File.Exists(OptionsPath))
                _options = JsonNode.Parse(await File.ReadAllTextAsync(OptionsPath, token)) as JsonObject
                    ?? throw new InvalidDataException("Magpie 提供方设置文件格式错误。");
            var config = new JsonObject();
            var prefer = new JsonObject();
            var projectionPath = Path.Combine(data, "plugins.json");
            if (File.Exists(projectionPath))
            {
                try
                {
                    if (JsonNode.Parse(await File.ReadAllTextAsync(projectionPath, token)) is JsonObject projection)
                    {
                        config = projection["config"] as JsonObject ?? config;
                        prefer = projection["prefer"] as JsonObject ?? prefer;
                    }
                }
                catch (JsonException) { throw new InvalidDataException("Magpie plugins.json 格式错误。"); }
            }
            var init = await client.CallAsync("init", new JsonObject
            {
                ["options"] = _options.DeepClone(),
                ["config"] = config.DeepClone(),
                ["prefer"] = prefer.DeepClone(),
                ["plugins"] = items,
                ["directory"] = data,
                ["piPath"] = Path.Combine(runtime, "pi.js")
            }, timeout.Token);
            if (init?["plugins"] is not JsonArray loaded || loaded.Count != _packages.Count)
                throw new InvalidDataException("Magpie 初始化结果与启用的插件不一致。");
            var bySpec = _packages.ToDictionary(package => package.Spec, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in loaded)
            {
                var id = row?["spec"]?.GetValue<string>() ?? "";
                if (!bySpec.TryGetValue(id, out var package) || !seen.Add(id))
                    throw new InvalidDataException("Magpie 返回了未知或重复的插件标识。");
                if (row?["error"] is not null)
                    throw new InvalidDataException($"{package.Key} 初始化失败，请检查插件入口和依赖。");
                var ids = Array.Empty<string>();
                if (row?["provides"] is JsonArray { Count: > 0 } provides)
                {
                    ids = provides.Select(p => p!.GetValue<string>()).ToArray();
                    if (ids.Any(p => !PluginCatalog.SafePluginKey(p) || !names.Add(p)) ||
                        Platforms.TryGetValue(package.Key, out var expected) && !ids.SequenceEqual(expected))
                        throw new InvalidDataException($"{package.Key} 的平台标识非法、重复或与启动时不一致。");
                    foreach (var platform in ids)
                    {
                        var label = row["displayNames"]?[platform]?.ToString().Trim();
                        DisplayNames.TryAdd(platform, label is { Length: > 0 and <= 100 } ? label : platform);
                    }
                }
                Platforms[package.Key] = ids;
                LoadedPackages[package.Key] = new MagpieLoadedPackage(package.Key, package.Spec, package.Target, ids,
                    CopyArray(row?["tools"]), CopyArray(row?["searches"]));
            }
            await Accounts.RestoreAsync(client, timeout.Token);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    internal static Dictionary<string, string> BuildEnvironment(string data, string? address)
    {
        var env = new Dictionary<string, string>();
        foreach (var key in new[]
        {
            "PATH", "PATHEXT", "SystemRoot", "WINDIR", "SYSTEMDRIVE", "ComSpec",
            "TEMP", "TMP", "TMPDIR", "LANG", "LC_ALL", "LC_CTYPE", "TZ",
            "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432",
            "USERPROFILE", "HOME", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA", "APPDATA",
            "USERNAME", "USER", "LOGNAME", "SHELL",
            "DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR",
            "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME",
            "XINGCHI_BROWSER", "XINGCHI_PROFILE",
            "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS"
        })
            if (Environment.GetEnvironmentVariable(key) is { } value) env[key] = value;
        MapEnvironment(env, "MAGPIE_HTTPS_PROXY", "MAGPIE_HTTPS_PROXY", "HTTPS_PROXY", "https_proxy");
        MapEnvironment(env, "MAGPIE_HTTP_PROXY", "MAGPIE_HTTP_PROXY", "HTTP_PROXY", "http_proxy");
        MapEnvironment(env, "MAGPIE_ALL_PROXY", "MAGPIE_ALL_PROXY", "ALL_PROXY", "all_proxy");
        MapEnvironment(env, "MAGPIE_NO_PROXY", "MAGPIE_NO_PROXY", "NO_PROXY", "no_proxy");
        if (!OperatingSystem.IsWindows()) env["PWD"] = Path.GetFullPath(data);
        env["MAGPIE_CONFIG_DIR"] = data;
        env["WB_CONFIG_DIR"] = data;
        env["MAGPIE_FINGERPRINT_DATA_DIR"] = Path.Combine(data, "fingerprint");
        if (!string.IsNullOrWhiteSpace(address)) env["MAGPIE_ADDR"] = address;
        if (!string.IsNullOrWhiteSpace(address)) env["MAGPIE_FINGERPRINT_GATEWAY"] = $"http://{address}";
        return env;
    }

    private static void MapEnvironment(Dictionary<string, string> env, string target, params string[] sources)
    {
        foreach (var source in sources)
            if (Environment.GetEnvironmentVariable(source) is { Length: > 0 } value)
            {
                env[target] = value;
                return;
            }
    }

    private static JsonArray CopyArray(JsonNode? value) =>
        value is JsonArray array ? array.DeepClone().AsArray() : [];

    internal async Task<JsonNode?> CallToolAsync(string key, string name, JsonObject args, int timeoutMs,
        string? agent, CancellationToken token)
    {
        if (!LoadedPackages.TryGetValue(key, out var package)) throw new PluginHostException("Magpie 未加载指定插件。");
        var client = await ClientAsync(token);
        return await client.CallAsync("tool", new JsonObject
        {
            ["spec"] = package.Spec,
            ["name"] = name,
            ["args"] = args.DeepClone(),
            ["ms"] = timeoutMs > 0 ? timeoutMs : 60_000,
            ["agent"] = agent ?? ""
        }, token);
    }

    internal async Task SyncAccountAsync(string platform, string id, CancellationToken token)
    {
        var client = await ClientAsync(token);
        await client.CallAsync("syncAccount", new JsonObject { ["provider"] = platform, ["key"] = MagpieAccounts.Key(platform, id) }, token);
        Interlocked.Increment(ref _invalidated);
    }

    internal async Task<JsonNode?> UsageAsync(string platform, string accountId, CancellationToken token)
    {
        var client = await ClientAsync(token);
        return await client.CallAsync("usage", new JsonObject
        {
            ["provider"] = platform,
            ["account"] = MagpieAccounts.Key(platform, accountId)
        }, token);
    }

    internal async Task<JsonNode?> CheckinAsync(string platform, string accountId, CancellationToken token)
    {
        var client = await ClientAsync(token);
        return await client.CallAsync("checkin", new JsonObject
        {
            ["provider"] = platform,
            ["account"] = MagpieAccounts.Key(platform, accountId)
        }, token);
    }

    internal async Task<JsonObject?> GatewayBeginAsync(JsonObject body, JsonObject context, CancellationToken token)
    {
        if (!HasGateway) return null;
        var client = await ClientAsync(token);
        var result = await client.CallAsync("gatewayRequest", new JsonObject
        {
            ["operation"] = "begin",
            ["body"] = body.DeepClone(),
            ["context"] = context.DeepClone()
        }, token);
        return result as JsonObject;
    }

    internal async Task GatewayFinishAsync(string id, string runToken, bool success, JsonObject? request, JsonNode? reply,
        CancellationToken token)
    {
        if (!HasGateway) return;
        var client = await ClientAsync(token);
        var payload = new JsonObject
        {
            ["operation"] = "finish",
            ["id"] = id,
            ["token"] = runToken,
            ["success"] = success
        };
        if (request is not null) payload["request"] = request.DeepClone();
        if (reply is not null) payload["reply"] = reply.DeepClone();
        await client.CallAsync("gatewayRequest", payload, token);
    }

    internal async Task GatewayCloseAsync(string id, string runToken, CancellationToken token)
    {
        if (!HasGateway) return;
        var client = await ClientAsync(token);
        await client.CallAsync("gatewayRequest", new JsonObject
        {
            ["operation"] = "close",
            ["id"] = id,
            ["token"] = runToken
        }, token);
    }

    internal JsonArray OptionsFor(string platform, JsonObject provider)
    {
        var options = provider["options"]?.DeepClone().AsArray() ?? [];
        var selected = _options[platform];
        foreach (var option in options.OfType<JsonObject>())
            option["value"] = (selected?[option["key"]!.GetValue<string>()] ?? option["default"])?.DeepClone();
        return options;
    }

    private static Task<JsonNode?> SendOptionsAsync(PluginHostClient client, JsonObject options, CancellationToken token)
        => client.CallAsync("setProviderOptions", new JsonObject { ["options"] = options.DeepClone() }, token);

    internal async Task SetOptionAsync(string platform, string key, bool value, CancellationToken token)
    {
        var provider = await ProviderAsync(platform, false, token);
        if (provider["options"] is not JsonArray options || !options.Any(o => o?["key"]?.ToString() == key))
            throw new ArgumentException("该平台未声明此选项。");
        await _start.WaitAsync(token);
        var temporary = OptionsPath + ".tmp";
        try
        {
            var next = _options.DeepClone().AsObject();
            next[platform] ??= new JsonObject();
            next[platform]![key] = value;
            await File.WriteAllTextAsync(temporary, next.ToJsonString(), token);
            // RPC 应答丢失或文件提交失败时，下一次请求先恢复磁盘上的选项。
            _restoreOptions = true;
            await SendOptionsAsync(_client!, next, token);
            File.Move(temporary, OptionsPath, overwrite: true);
            _options = next;
            _restoreOptions = false;
            Interlocked.Increment(ref _invalidated);
        }
        finally
        {
            _start.Release();
            File.Delete(temporary);
        }
    }

    public async Task<JsonObject> ProviderAsync(string platform, bool refresh, CancellationToken token)
    {
        await _list.WaitAsync(token);
        try
        {
            var client = await ClientAsync(token);
            var version = Interlocked.Read(ref _invalidated);
            if (refresh || _providers is null || _listed != version || DateTimeOffset.UtcNow >= _expires)
            {
                _providers = await client.CallAsync("providers", null, token) as JsonArray
                    ?? throw new PluginHostException("Magpie 没有返回平台列表。");
                _listed = version;
                _expires = DateTimeOffset.UtcNow.AddMinutes(5);
            }
            return _providers.OfType<JsonObject>().SingleOrDefault(p => p["id"]?.ToString() == platform)
                ?? throw new PluginHostException("Magpie 未找到指定平台。");
        }
        finally { _list.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        // 与异常退出后的重启互斥，确保启动中的 Bun 也被这一轮释放。
        await _start.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            if (_client is not null) await _client.DisposeAsync();
        }
        finally { _start.Release(); }
    }
}
