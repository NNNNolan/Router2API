using System.Globalization;
using System.Text.Json.Nodes;
using Router.Contracts.Domain;
using Router.Contracts.Host;
using Router.Host.Plugins.Magpie;
using Router.Host.Privacy;
using Router.Infrastructure.Services;

namespace Router.Host.Api;

/// <summary>专用回环 Magpie 网关端口；仅该端口上的原始回环 /v1 请求免下游 API Key。</summary>
internal sealed class MagpieGatewayAccess
{
    internal const string RouteModelItem = "Router2API.RouteModel";
    internal const string PinItem = "Router2API.MagpiePin";
    internal const string RouteItem = "Router2API.MagpieRoute";
    private int _port;

    internal int Port
    {
        get => Volatile.Read(ref _port);
        set => Volatile.Write(ref _port, value);
    }

    internal string? Address => Port is > 0 and <= 65535 ? $"127.0.0.1:{Port}" : null;

    internal bool Owns(HttpContext context) => Port is > 0 && context.Connection.LocalPort == Port;

    internal bool IsTrusted(HttpContext context) => Owns(context) && RawConnection.IsLoopback(context);
}

internal sealed class MagpieRouteEntry(long id, string? session, DateTimeOffset createdAt)
{
    internal long Id { get; } = id;
    internal string? Session { get; } = session;
    internal DateTimeOffset CreatedAt { get; } = createdAt;
    internal string? Provider { get; private set; }
    internal string? Model { get; private set; }
    internal string? Who { get; private set; }
    internal string? Account { get; private set; }
    internal int Status { get; private set; }
    internal bool Done { get; private set; }

    internal void Complete(string? provider, string? model, int status, string? who, string? account)
    {
        Provider = provider;
        Model = model;
        Status = status;
        Who = who;
        Account = account;
        Done = true;
    }
}

internal sealed class MagpieRouteTracker(TimeProvider? timeProvider = null)
{
    private const int Capacity = 4096;
    private const long MaxSafeId = 9_007_199_254_740_991;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<long, MagpieRouteEntry> _routes = new();
    private long _next;

    internal MagpieRouteEntry Start(string? session)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            foreach (var expired in _routes.Values.Where(route => now - route.CreatedAt >= Lifetime).Select(route => route.Id).ToArray())
                _routes.Remove(expired);
            while (_routes.Count >= Capacity)
            {
                var oldest = _routes.Values.MinBy(route => route.CreatedAt)!.Id;
                _routes.Remove(oldest);
            }
            var id = ++_next;
            if (id > MaxSafeId)
            {
                _next = id = 1;
                while (_routes.ContainsKey(id)) id = ++_next;
            }
            var entry = new MagpieRouteEntry(id, session is { Length: > 0 } ? session : null, now);
            _routes[id] = entry;
            return entry;
        }
    }

    internal MagpieRouteEntry? Find(long id)
    {
        MagpieRouteEntry? entry;
        lock (_gate) _routes.TryGetValue(id, out entry);
        if (entry is not null && _time.GetUtcNow() - entry.CreatedAt >= Lifetime)
        {
            lock (_gate) _routes.Remove(id);
            return null;
        }
        return entry;
    }

    // ponytail: 线性扫描有上限的路由表；路由查询变热再加会话索引。
    internal MagpieRouteEntry? FindBySession(string session)
    {
        if (string.IsNullOrEmpty(session)) return null;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            return _routes.Values
                .Where(route => string.Equals(route.Session, session, StringComparison.Ordinal) && now - route.CreatedAt < Lifetime)
                .MaxBy(route => route.Id);
        }
    }
}

internal sealed record MagpieAccountIdentity(string Provider, string User, string Alias, string? AccountId, string? Uid,
    bool On, string Kind);

internal sealed record MagpieAccountPin(string AccountId, string? Who, string? Account, bool Matched);

internal static class MagpieGatewayAccounts
{
    internal const string AccountHeader = "X-Magpie-Account";
    internal const string SessionHeader = "X-Magpie-Session";
    private const string UnmatchedPrefix = "\0magpie-account-missing:";
    private const int MaxAccounts = 2000;

    internal static MagpieAccountIdentity? Describe(Account account)
    {
        if (account.Credential is not MagpieCredential credential) return null;
        var summary = MagpieAccounts.Summary(credential);
        string? Text(string key) => summary.TryGetValue(key, out var value) ? value as string : null;
        var accountId = Text("accountId");
        var uid = Text("uid");
        var authType = Text("authType");
        var label = string.IsNullOrWhiteSpace(account.Label) ? null : account.Label.Trim();
        var user = First(accountId, uid, label, account.Id) ?? account.Id;
        var alias = First(label, user) ?? user;
        return new MagpieAccountIdentity(account.Platform, user, alias, accountId, uid,
            account.Status.State is ResourceState.Active or ResourceState.Cooling,
            authType == "api" ? "key" : "account");
    }

    internal static async Task<List<Account>> ListAsync(IAccountService accounts, IPlatformRegistry platforms, CancellationToken token)
    {
        var result = new List<Account>();
        for (var page = 1; page <= 20; page++)
        {
            var batch = await accounts.QueryAsync(new AccountQuery(Page: page, PageSize: 100), token);
            foreach (var account in batch.Items)
                if (account.Credential is MagpieCredential && platforms.Get(account.Platform) is { Enabled: true })
                    result.Add(account);
            if (page >= batch.TotalPages) break;
        }
        return result;
    }

    internal static Account? Match(IEnumerable<Account> accounts, string value, IReadOnlySet<string>? allowedPlatforms)
    {
        var wanted = value.Trim();
        if (wanted.Length == 0) return null;
        Account? best = null;
        var bestScore = 0;
        foreach (var account in accounts)
        {
            if (allowedPlatforms is { Count: > 0 } && !allowedPlatforms.Contains(account.Platform)) continue;
            var identity = Describe(account);
            if (identity is null) continue;
            var score = 0;
            if (Same(account.Id, wanted)) score = Math.Max(score, 5);
            if (Same(identity.AccountId, wanted) || Same(identity.Uid, wanted)) score = Math.Max(score, 4);
            if (Same(identity.User, wanted)) score = Math.Max(score, 3);
            if (Same(identity.Alias, wanted)) score = Math.Max(score, 2);
            if (score <= bestScore) continue;
            best = account;
            bestScore = score;
        }
        return best;
    }

    internal static string? DecodeHeader(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim();
        if (value.Length > 1024) return "";
        try { value = Uri.UnescapeDataString(value).Trim(); }
        catch (UriFormatException) { return ""; }
        return value.Length is > 0 and <= 512 ? value : "";
    }

    internal static async Task<MagpieAccountPin?> ResolvePinAsync(AdapterRequest request, HttpContext httpContext, CancellationToken token)
    {
        var decoded = DecodeHeader(httpContext.Request.Headers[AccountHeader].ToString());
        if (decoded is null) return null;
        if (decoded.Length == 0) return Unmatched();
        var services = httpContext.RequestServices;
        var accounts = services.GetService<IAccountService>();
        var platforms = services.GetService<IPlatformRegistry>();
        if (accounts is null || platforms is null) return Unmatched();
        var allowed = CandidatePlatforms(request.Model, services.GetService<ModelMappingStore>(), platforms);
        var match = Match(await ListAsync(accounts, platforms, token), decoded, allowed);
        if (match is null) return Unmatched();
        var identity = Describe(match)!;
        return new MagpieAccountPin(match.Id, identity.User, $"{identity.Provider}/{identity.User}", true);
    }

    internal static string? Session(HttpContext context)
    {
        var value = context.Request.Headers[SessionHeader].ToString().Trim();
        return value.Length is > 0 and <= 256 ? value : null;
    }

    private static HashSet<string>? CandidatePlatforms(string model, ModelMappingStore? mappings, IPlatformRegistry platforms)
    {
        var tests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slash = model.IndexOf('/');
        if (slash > 0 && platforms.Get(model[..slash]) is not null) tests.Add(model[..slash]);
        if (tests.Count == 0 && mappings?.Find(model) is { Enabled: true } mapping)
            foreach (var target in mapping.Targets)
                if (target.Enabled && platforms.Get(target.Platform) is not null) tests.Add(target.Platform);
        return tests.Count > 0 ? tests : null;
    }

    private static MagpieAccountPin Unmatched() => new(UnmatchedPrefix + Guid.NewGuid().ToString("N"), null, null, false);

    private static string? First(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static bool Same(string? candidate, string wanted) =>
        candidate is { Length: > 0 } && string.Equals(candidate.Trim(), wanted, StringComparison.OrdinalIgnoreCase);
}

internal static class MagpieGatewayModels
{
    private static readonly string[] AllNativeEndpoints = ["/v1/messages", "/v1/responses", "/v1/chat/completions"];

    internal static JsonArray Rows(IReadOnlyList<ModelDescriptor> models)
    {
        var rows = new JsonArray();
        foreach (var model in models)
        {
            var slash = model.Id.IndexOf('/');
            if (slash <= 0) continue;
            if (model.PreferredEndpoint is { } preferred && preferred is not
                ("/v1/messages" or "/v1/responses" or "/v1/chat/completions")) continue;
            string[] endpoints = model.PreferredEndpoint is { } endpoint ? [endpoint] : AllNativeEndpoints;
            rows.Add(new JsonObject
            {
                ["id"] = model.Id,
                ["object"] = "model",
                ["owned_by"] = model.Id[..slash],
                ["magpie_by"] = model.Id[..slash],
                ["name"] = model.DisplayName,
                ["display_name"] = model.DisplayName,
                ["native_endpoints"] = Strings(endpoints),
                ["reasoning_levels"] = Strings(model.ReasoningLevels ?? []),
                ["service_tiers"] = new JsonArray(),
                ["context_window"] = model.ContextWindow,
                ["supports_reasoning"] = model.SupportsReasoning,
                ["free"] = model.IsFree
            });
        }
        return rows;
    }

    private static JsonArray Strings(IEnumerable<string> values) =>
        new(values.Select(value => (JsonNode?)value).ToArray());
}

internal static class MagpieGatewayEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/v1/magpie/quotas", QuotasAsync);
        app.MapGet("/v1/magpie/accounts", AccountsAsync);
        app.MapGet("/v1/magpie/route", RouteAsync);
    }

    private static async Task<IResult> QuotasAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Allowed(context) is false) return Results.NotFound();
        var services = context.RequestServices;
        var accounts = services.GetRequiredService<IAccountService>();
        var platforms = services.GetRequiredService<IPlatformRegistry>();
        var data = new JsonArray();
        foreach (var account in await MagpieGatewayAccounts.ListAsync(accounts, platforms, cancellationToken))
        {
            if (MagpieGatewayAccounts.Describe(account) is not { On: true, Kind: "account" } identity) continue;
            data.Add(new JsonObject
            {
                ["kind"] = "subscription",
                ["provider"] = identity.Provider,
                ["user"] = identity.User,
                ["alias"] = identity.Alias,
                ["plan"] = ""
            });
        }
        return Results.Json(new JsonObject { ["data"] = data });
    }

    private static async Task<IResult> AccountsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Allowed(context) is false) return Results.NotFound();
        var services = context.RequestServices;
        var accounts = services.GetRequiredService<IAccountService>();
        var platforms = services.GetRequiredService<IPlatformRegistry>();
        var data = new JsonArray();
        foreach (var account in await MagpieGatewayAccounts.ListAsync(accounts, platforms, cancellationToken))
        {
            if (MagpieGatewayAccounts.Describe(account) is not { } identity) continue;
            var row = new JsonObject
            {
                ["kind"] = identity.Kind,
                ["provider"] = identity.Provider,
                ["on"] = identity.On,
                ["plan"] = ""
            };
            if (identity.Kind == "account") row["user"] = identity.User;
            data.Add(row);
        }
        return Results.Json(new JsonObject { ["data"] = data });
    }

    private static IResult RouteAsync(HttpContext context)
    {
        if (Allowed(context) is false) return Results.NotFound();
        var tracker = context.RequestServices.GetRequiredService<MagpieRouteTracker>();
        MagpieRouteEntry? entry = null;
        if (long.TryParse(context.Request.Query["id"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
            entry = tracker.Find(id);
        else if (context.Request.Query["session"].ToString() is { Length: > 0 } session)
            entry = tracker.FindBySession(session);
        if (entry is null) return Results.NotFound(new { error = "route not found" });
        return Results.Json(RoutePayload(entry));
    }

    internal static JsonObject RoutePayload(MagpieRouteEntry entry)
    {
        JsonObject Create()
        {
            var tries = new JsonArray();
            if (entry.Done)
                tries.Add(new JsonObject
                {
                    ["done"] = true,
                    ["status"] = entry.Status,
                    ["model"] = entry.Model ?? "",
                    ["who"] = entry.Who ?? "",
                    ["account"] = entry.Account ?? ""
                });
            return new JsonObject
            {
                ["id"] = entry.Id,
                ["model"] = entry.Model,
                ["provider"] = entry.Provider,
                ["tries"] = tries
            };
        }
        var route = Create();
        var payload = route.DeepClone().AsObject();
        payload["route"] = Create();
        return payload;
    }

    private static bool Allowed(HttpContext context) =>
        context.RequestServices.GetService<MagpieGatewayAccess>()?.IsTrusted(context) == true;
}
