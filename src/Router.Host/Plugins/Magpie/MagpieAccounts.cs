using System.Text.Json;
using System.Text.Json.Nodes;
using Router.Contracts.Domain;
using Router.Contracts.Host;

namespace Router.Host.Plugins.Magpie;

// Bun 只缓存运行中的账号。每次写回都要校验平台归属和数据库修订号。
internal sealed class MagpieAccounts(string directory, ILogger logger, Func<CancellationToken, Task>? onChanged = null)
{
    private readonly Dictionary<string, LoadedPlatform> _platforms = new(StringComparer.Ordinal);
    internal string? LoginPlugin { get; set; }

    internal static string Key(string platform, string id) => platform + "#" + id;

    private Task NotifyChangedAsync(CancellationToken token) => onChanged?.Invoke(token) ?? Task.CompletedTask;

    internal async Task BindAsync(IEnumerable<LoadedPlatform> platforms, PluginHostClient client, CancellationToken token)
    {
        JsonObject? legacy = null;
        var changed = false;
        foreach (var platform in platforms)
        {
            _platforms.Add(platform.Name, platform);
            var service = platform.Host.Services.Accounts;
            foreach (var account in await service.ListAsync(platform.Name, token))
            {
                if (account.Credential is not CustomCredential old || !old.Fields.TryGetValue("magpieAccount", out var slot) ||
                    slot is null || (slot != platform.Name && !slot.StartsWith(platform.Name + "#", StringComparison.Ordinal))) continue;
                legacy ??= await ReadLegacyAsync(token);
                var auth = legacy[slot] as JsonObject;
                if (auth is null)
                {
                    logger.LogWarning("Magpie 登录记录缺失，请为平台 {Platform} 的账号 {Id} 重新授权", platform.Name, account.Id);
                    auth = new JsonObject { ["type"] = "signedOut", ["accountId"] = old.Fields.GetValueOrDefault("accountId"),
                        ["uid"] = old.Fields.GetValueOrDefault("uid") };
                }
                await UpdateAsync(service, account, auth, token);
                changed = true;
            }
        }
        await RestoreAsync(client, token);
        if (changed) await NotifyChangedAsync(token);
    }

    private async Task<JsonObject> ReadLegacyAsync(CancellationToken token)
    {
        var path = Path.Combine(directory, "plugin-auth.json");
        var backup = path + ".bak";
        var merged = new JsonObject();
        if (File.Exists(path))
        {
            try
            {
                if (JsonNode.Parse(await File.ReadAllTextAsync(path, token)) is JsonObject current)
                    merged = current.DeepClone().AsObject();
            }
            catch (JsonException)
            {
                logger.LogWarning("Magpie 旧登录文件损坏，尝试从备份迁移已关联账号。");
            }
        }
        if (!File.Exists(backup)) return merged;
        try
        {
            if (JsonNode.Parse(await File.ReadAllTextAsync(backup, token)) is not JsonObject legacy) return merged;
            foreach (var (key, value) in legacy) merged[key] = value?.DeepClone();
        }
        catch (JsonException) { }
        return merged;
    }

    internal async Task RestoreAsync(PluginHostClient client, CancellationToken token)
    {
        client.AccountRequest = HandleAsync;
        foreach (var platform in _platforms.Values)
            await SyncAsync(client, platform.Name, token);
    }

    private async Task SyncAsync(PluginHostClient client, string name, CancellationToken token)
    {
        var accounts = await _platforms[name].Host.Services.Accounts.ListAsync(name, token);
        var rows = new JsonArray();
        foreach (var account in accounts)
            if (account.Credential is MagpieCredential) rows.Add(Snapshot(account));
        await client.CallAsync("syncAccounts", new JsonObject { ["provider"] = name, ["accounts"] = rows }, token);
    }

    private static JsonObject Snapshot(Account account) => new()
    {
        ["key"] = Key(account.Platform, account.Id), ["version"] = account.CredentialVersion,
        ["disabled"] = account.Status.State is ResourceState.Disabled or ResourceState.Invalid,
        ["auth"] = JsonNode.Parse(((MagpieCredential)account.Credential).Auth.GetRawText())
    };

    private async Task<JsonObject> HandleAsync(JsonObject request)
    {
        var name = request["provider"]!.GetValue<string>();
        var platform = _platforms[name];
        var service = platform.Host.Services.Accounts;
        var key = request["key"]?.GetValue<string>();
        var login = request["login"]?.GetValue<bool>() == true;
        if (login && LoginPlugin != platform.PluginKey) throw new InvalidOperationException("登录平台与插件不匹配。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        Account account;
        if (key is null && login)
        {
            account = new Account { Platform = name, PluginKey = platform.PluginKey };
        }
        else
        {
            if (key is null || !key.StartsWith(name + "#", StringComparison.Ordinal)) throw new InvalidDataException();
            var existing = await service.GetAsync(key[(name.Length + 1)..], token);
            if (existing?.Platform != name || existing.Credential is not MagpieCredential) return new JsonObject { ["missing"] = true };
            if (request["read"]?.GetValue<bool>() == true)
            {
                if (existing.Status.State == ResourceState.Active && existing.CredentialVersion == request["version"]?.GetValue<long>())
                    return new JsonObject { ["unchanged"] = true };
                return Snapshot(existing);
            }
            if (existing.CredentialVersion != request["version"]?.GetValue<long>())
                throw new InvalidOperationException("账号授权已变更，请重试。");
            account = existing;
        }
        var auth = request["auth"] as JsonObject ?? throw new InvalidDataException();
        var saved = await UpdateAsync(service, account, auth, token, create: key is null);
        await NotifyChangedAsync(token);
        return new JsonObject { ["key"] = Key(name, saved.Id), ["version"] = saved.CredentialVersion,
            ["label"] = saved.Label, ["disabled"] = saved.Status.State is ResourceState.Disabled or ResourceState.Invalid };
    }

    private static async Task<Account> UpdateAsync(IPluginAccounts service, Account account, JsonObject auth, CancellationToken token, bool create = false)
    {
        if (auth["type"]?.ToString() is not ("oauth" or "api" or "signedOut")) throw new InvalidDataException("未知的 Magpie 授权类型。");
        var credential = new MagpieCredential(account.Id, JsonSerializer.SerializeToElement(auth));
        var previous = account.Credential;
        if (previous is MagpieCredential old && JsonElement.DeepEquals(old.Auth, credential.Auth)) return account;
        var fields = new List<string> { "credential", "expiresAt" };
        var signedOut = auth["type"]!.ToString() == "signedOut";
        if (signedOut && account.Status.State != ResourceState.Disabled)
        {
            account.Status.State = ResourceState.Invalid;
            fields.Add("status.state");
        }
        else if (!signedOut && account.Status.State == ResourceState.Invalid && previous is MagpieCredential prior &&
                 prior.Auth.GetProperty("type").GetString() == "signedOut")
        {
            account.Status.State = ResourceState.Active;
            fields.Add("status.state");
        }
        var original = previous switch
        {
            MagpieCredential stored => Label(stored, account.Id),
            CustomCredential custom => custom.Fields.GetValueOrDefault("magpieAccount"),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(account.Label) || account.Label == original)
        {
            account.Label = Label(credential, account.Id);
            fields.Add("label");
        }
        account.Credential = credential;
        account.ExpiresAt = long.TryParse(auth["expires"]?.ToString(), out var ms) && ms is > 0 and <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        return create ? await service.SaveAsync(account, token) : await service.PatchAsync(account, fields, token);
    }

    // 管理接口只允许展示身份字段，绝不转发原始授权对象或任意 metadata。
    internal static Dictionary<string, object?> Summary(MagpieCredential credential)
    {
        var auth = credential.Auth;
        var metadata = auth.TryGetProperty("metadata", out var md) ? md : default;
        static string? Text(JsonElement element, string field) => element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(field, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
                ? value.ToString().Trim() : null;
        var key = Text(auth, "key");
        var access = Text(auth, "access");
        var refresh = Text(auth, "refresh");
        string? Identity(params string?[] values) => values.FirstOrDefault(value =>
            value is { Length: > 0 and <= 512 } && value != key && value != access && value != refresh);
        var type = Text(auth, "type");
        var result = new Dictionary<string, object?> { ["authType"] = type, ["refreshSupported"] = !string.IsNullOrEmpty(refresh) };
        var name = Identity(Text(auth, "accountId"), Text(metadata, "email"), Text(auth, "email"), Text(metadata, "accountId"),
            Text(auth, "username"), Text(metadata, "username"));
        var uid = Identity(Text(auth, "uid"), Text(auth, "userId"), Text(metadata, "uid"), Text(metadata, "userId"));
        if (name is not null) result["accountId"] = name;
        if (uid is not null) result["uid"] = uid;
        if (type == "api" && key is { Length: >= 12 }) result["hint"] = key[^4..];
        return result;
    }

    private static string Label(MagpieCredential credential, string id)
    {
        var fields = Summary(credential);
        var name = (fields.GetValueOrDefault("accountId") ?? fields.GetValueOrDefault("uid")) as string;
        if (!string.IsNullOrWhiteSpace(name))
        {
            if (name.Length <= 128) return name;
            var end = char.IsHighSurrogate(name[126]) ? 126 : 127;
            return name[..end] + "…";
        }
        if (fields.GetValueOrDefault("hint") is { } hint) return $"API Key ····{hint}";
        var type = fields["authType"] switch { "oauth" => "OAuth", "api" => "API Key", _ => "Magpie" };
        return $"{type} · {id[..Math.Min(8, id.Length)]}";
    }
}
