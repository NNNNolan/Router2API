using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Router.Host.Configuration;
using Router.Host.Security;

namespace Router.Host.Api;

internal sealed record DashboardProxyGrant(string PluginKey, string Revision, string SessionId, DateTimeOffset ExpiresAt,
    int? ServicePort = null);

/// <summary>绑定管理员会话的短期看板/页面服务代理令牌，供沙箱 iframe 在无 Cookie 的请求中携带。</summary>
internal sealed class DashboardProxyGrants(AdminAuthService auth, IOptionsMonitor<AuthOptions> options)
{
    private readonly ConcurrentDictionary<string, DashboardProxyGrant> _grants = new(StringComparer.Ordinal);

    internal string Issue(string pluginKey, string revision, string sessionId)
        => Store(pluginKey, revision, sessionId, null);

    internal string IssuePageService(string pluginKey, int servicePort, string sessionId)
        => Store(pluginKey, servicePort.ToString(System.Globalization.CultureInfo.InvariantCulture), sessionId, servicePort);

    private string Store(string pluginKey, string revision, string sessionId, int? servicePort)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (token, grant) in _grants)
            if (grant.ExpiresAt <= now) _grants.TryRemove(token, out _);

        var value = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var hours = options.CurrentValue.Admin.SessionLifetimeHours;
        _grants[value] = new DashboardProxyGrant(pluginKey, revision, sessionId, now.AddHours(hours > 0 ? hours : 12), servicePort);
        return value;
    }

    internal DashboardProxyGrant? Resolve(string token)
    {
        if (!_grants.TryGetValue(token, out var grant)) return null;
        if (grant.ExpiresAt > DateTimeOffset.UtcNow && auth.Validate(grant.SessionId) is { } principal &&
            principal.Roles.Contains("admin", StringComparer.OrdinalIgnoreCase))
            return grant;

        _grants.TryRemove(token, out _);
        return null;
    }
}
