using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using Router.Contracts.Domain;
using Router.Host.Plugins.Magpie;

namespace Router.Host.Plugins;

internal sealed record MagpieLogin(string Action, string? Provider = null, int Method = 0,
    Dictionary<string, string>? Inputs = null, string? Key = null, string? Code = null,
    string? Session = null, string? Generation = null, string? AccountId = null);

internal sealed record MagpieLoginLinked(
    [property: JsonPropertyName("linked")] bool Linked,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("label")] string? Label);

internal sealed record MagpieLoginProvider(string PluginKey, string Provider, string ProviderName);

internal sealed record MagpieLoginScope(string Provider, string? AccountId = null, MagpieLoginSessionScope? Sessions = null);

internal sealed class MagpieLoginSessionScope
{
    private const int MaxSessions = 128;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _sessions = new(StringComparer.Ordinal);

    internal string Issue(string generation, string session)
    {
        lock (_gate)
        {
            Cleanup();
            if (_sessions.Count >= MaxSessions) _sessions.Remove(_sessions.Keys.First());
            var alias = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _sessions[alias] = new Entry(generation, session, DateTimeOffset.UtcNow.Add(Lifetime));
            return alias;
        }
    }

    internal string? Resolve(string alias, string generation)
    {
        lock (_gate)
        {
            Cleanup();
            if (!_sessions.TryGetValue(alias, out var entry) ||
                !string.Equals(entry.Generation, generation, StringComparison.Ordinal)) return null;
            _sessions.Remove(alias);
            return entry.Session;
        }
    }

    internal void Clear()
    {
        lock (_gate) _sessions.Clear();
    }

    private void Cleanup()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var key in _sessions.Where(item => item.Value.ExpiresAt <= now).Select(item => item.Key).ToArray())
            _sessions.Remove(key);
    }

    private sealed record Entry(string Generation, string Session, DateTimeOffset ExpiresAt);
}

internal sealed record MagpieOption(string Provider, string Key, bool Value);

public sealed partial class PluginCatalog
{
    internal async Task<bool> SetMagpieOptionAsync(string id, MagpieOption option, CancellationToken token)
    {
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is null || !_magpie.Platforms.TryGetValue(id, out var platforms) || !platforms.Contains(option.Provider))
                throw new InvalidOperationException("请先启用该平台对应的 Magpie 插件。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await _magpie.SetOptionAsync(option.Provider, option.Key, option.Value, timeout.Token);
            modelCatalog.Invalidate(option.Provider);
            return option.Value;
        }
        catch (PluginHostException) { throw new InvalidOperationException("无法更新 Magpie 提供方设置。"); }
        finally { _reloadLock.Release(); }
    }

    internal async Task<JsonObject> MagpieUsageAsync(string id, string provider, string accountId, CancellationToken token)
    {
        if (!SafePluginKey(id) || string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(accountId) ||
            provider.Length > 100 || accountId.Length > 256)
            throw new ArgumentException("无效的 Magpie 账号参数。");
        MagpieHost host;
        RuntimePlugin plugin;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is null || !_magpie.Platforms.TryGetValue(id, out var platforms) || !platforms.Contains(provider) ||
                !_plugins.TryGetValue(id, out var active) || active.Descriptor.State != "Active")
                throw new InvalidOperationException("请先启用该 Magpie 插件。");
            var package = active.Package ?? throw new InvalidOperationException("请先启用该 Magpie 插件。");
            var targetPlatform = package.Platforms.Single(p => p.Name == provider);
            var account = await targetPlatform.Host.Services.Accounts.GetAsync(accountId, token);
            if (account is null || account.Platform != provider || account.Credential is not MagpieCredential)
                throw new InvalidOperationException("账号不存在或不属于该 Magpie 平台。");
            host = _magpie;
            plugin = active;
            if (!plugin.TryEnterEndpoint())
                throw new InvalidOperationException("插件正在重载，请稍后重试。");
        }
        finally { _reloadLock.Release(); }
        try
        {
            return await host.UsageAsync(provider, accountId, timeout.Token) as JsonObject
                ?? throw new InvalidOperationException("Magpie 未返回积分信息。");
        }
        catch (PluginHostException) { throw new InvalidOperationException("无法读取该 Magpie 账号的积分信息。"); }
        finally { plugin.ExitEndpoint(); }
    }

    internal async Task<MagpieLoginProvider[]> MagpiePublicProvidersAsync(CancellationToken token)
    {
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is null) return [];
            var providers = new List<MagpieLoginProvider>();
            foreach (var (pluginKey, platformNames) in _magpie.Platforms)
            {
                if (!_plugins.TryGetValue(pluginKey, out var plugin) || plugin.Descriptor.State != "Active" ||
                    plugin.Descriptor.Runtime != "magpie" || plugin.Package is null) continue;
                foreach (var provider in platformNames)
                    providers.Add(new MagpieLoginProvider(pluginKey, provider,
                        _magpie.DisplayNames.GetValueOrDefault(provider, provider)));
            }
            return providers
                .OrderBy(item => item.PluginKey, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.ProviderName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        finally { _reloadLock.Release(); }
    }

    internal async Task<object> MagpieLoginAsync(string id, MagpieLogin request, CancellationToken token,
        MagpieLoginScope? scope = null)
    {
        if (scope is not null) request = request with { Provider = scope.Provider, AccountId = scope.AccountId };
        MagpieHost host;
        RuntimePlugin plugin;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is null || !_magpie.Platforms.ContainsKey(id) || !_plugins.TryGetValue(id, out var active) ||
                active.Descriptor.State != "Active" || active.Package is null)
                throw new InvalidOperationException("请先启用该 Magpie 插件。");
            if (scope is not null && active.Descriptor.Runtime != "magpie")
                throw new InvalidOperationException("请先启用该 Magpie 订阅插件。");
            host = _magpie;
            plugin = active;
            await host.SignIn.WaitAsync(timeout.Token);
            if (!plugin.TryEnterEndpoint())
            {
                host.SignIn.Release();
                throw new InvalidOperationException("插件正在重载，请重新登录。");
            }
        }
        finally { _reloadLock.Release(); }
        try
        {
            if (request.Action is "apiKey" or "callback") host.Accounts.LoginPlugin = plugin.Package!.PluginKey;
            return await LoginStepAsync(host, plugin, request, timeout.Token, scope);
        }
        catch (PluginHostException exception)
        {
            throw new InvalidOperationException(
                LoginFailure(exception.Message, "Magpie 登录失败，请检查登录方式或重新开始授权。"));
        }
        finally
        {
            host.Accounts.LoginPlugin = null;
            host.SignIn.Release();
            plugin.ExitEndpoint();
        }
    }

    private async Task<object> LoginStepAsync(MagpieHost host, RuntimePlugin plugin, MagpieLogin request, CancellationToken token,
        MagpieLoginScope? scope = null)
    {
        var package = plugin.Package!;
        if (scope is not null && !package.Platforms.Any(p => string.Equals(p.Name, scope.Provider, StringComparison.Ordinal)))
            throw new InvalidOperationException("该 Magpie 登录平台已不可用。");
        if (request.Action == "methods")
        {
            var providers = new JsonArray();
            foreach (var platform in package.Platforms)
            {
                if (scope is not null && !string.Equals(platform.Name, scope.Provider, StringComparison.Ordinal)) continue;
                var row = await host.ProviderAsync(platform.Name, false, token);
                providers.Add(new JsonObject
                {
                    ["id"] = platform.Name, ["name"] = row["name"]?.DeepClone(),
                    ["methods"] = row["methods"]?.DeepClone(),
                    ["options"] = scope is null ? host.OptionsFor(platform.Name, row) : new JsonArray()
                });
            }
            return providers;
        }
        if (request.Action is not ("prompt" or "authorize" or "apiKey" or "callback") || request.Method < 0 ||
            !package.Platforms.Any(p => p.Name == request.Provider)) throw new ArgumentException("无效的 Magpie 登录操作。");
        var client = await host.ClientAsync(token);
        var parameters = new JsonObject
        {
            ["provider"] = request.Provider, ["method"] = request.Method,
            ["inputs"] = System.Text.Json.JsonSerializer.SerializeToNode(request.Inputs ?? [])
        };
        if (request.AccountId is { } id && request.Action is "authorize" or "apiKey")
        {
            var targetPlatform = package.Platforms.Single(p => p.Name == request.Provider);
            var account = await targetPlatform.Host.Services.Accounts.GetAsync(id, token);
            if (account?.Platform != targetPlatform.Name) throw new InvalidOperationException("账号已删除或平台不匹配。");
            parameters["account"] = MagpieAccounts.Key(targetPlatform.Name, id);
        }
        if (request.Action == "callback")
        {
            if (request.Generation != host.Generation || string.IsNullOrEmpty(request.Session))
                throw new InvalidOperationException("插件已重载，请重新登录。");
            var session = scope?.Sessions is { } sessions
                ? sessions.Resolve(request.Session, host.Generation)
                : request.Session;
            if (string.IsNullOrEmpty(session))
                throw new InvalidOperationException("登录会话已失效，请重新开始授权。");
            parameters["session"] = session;
            parameters["code"] = request.Code;
        }
        if (request.Action == "apiKey")
        {
            var providerInfo = await host.ProviderAsync(request.Provider!, false, token);
            if (providerInfo["methods"] is not JsonArray methods || request.Method >= methods.Count ||
                methods[request.Method] is not JsonObject method || method["type"]?.ToString() != "api")
                throw new ArgumentException("提供方未声明该登录方式。");
            if (method["keyAsked"]?.GetValue<bool>() != true && method["keyless"]?.GetValue<bool>() != true &&
                string.IsNullOrWhiteSpace(request.Key)) throw new ArgumentException("请输入 API Key。");
            parameters["key"] = request.Key;
        }
        var result = await client.CallAsync(request.Action, parameters, token);
        if (request.Action == "prompt") return new { prompt = result?["prompt"] };
        if (result?["ok"]?.GetValue<bool>() != true)
            throw new InvalidOperationException(
                LoginFailure(result?["error"]?.ToString(), "提供方未完成授权，请检查输入后重试。"));
        if (request.Action == "authorize")
        {
            var session = result["session"]?.ToString();
            if (string.IsNullOrEmpty(session)) throw new InvalidOperationException("Magpie 未返回授权会话。");
            return new { session = scope?.Sessions?.Issue(host.Generation, session) ?? session, generation = host.Generation, url = result["url"],
                instructions = result["instructions"], method = result["method"], opened = result["opened"]?.GetValue<bool>() == true };
        }

        var provider = result["provider"]?.ToString();
        var target = package.Platforms.SingleOrDefault(p => p.Name == provider);
        var slot = result["account"]?.ToString();
        if (target is null || provider is null || slot is null || !slot.StartsWith(provider + "#", StringComparison.Ordinal))
            throw new InvalidOperationException("Magpie 返回的账号与平台不匹配。");
        modelCatalog.Invalidate(target.Name);
        return new MagpieLoginLinked(true, provider, result["label"]?.ToString());
    }

    private static string LoginFailure(string? detail, string fallback)
    {
        var text = string.Join(' ', (detail ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) return fallback;
        if (text.Length > 500) text = text[..500];
        return "Magpie 登录失败：" + text;
    }
}
