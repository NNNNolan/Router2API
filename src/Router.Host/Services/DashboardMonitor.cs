using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Options;
using Router.Contracts.Host;
using Router.Host.Configuration;
using Router.Host.Plugins;

namespace Router.Host.Services;

internal sealed record DashboardHealth(string State, int? Port = null, int? Status = null);
internal sealed record DashboardObservation(DashboardHealth Health, DateTimeOffset CheckedAt, int DurationMs);

/// <summary>所有已启用的看板共享一个检查循环。只读取首页响应头或宿主已知端口的监听状态。</summary>
internal sealed class DashboardMonitor(IPluginCatalog catalog, IConfiguration configuration, IHttpClientFactory clients,
    IOptionsMonitor<AuthOptions> auth, IPluginLogSink logs, ILogger<DashboardMonitor> logger) : BackgroundService
{
    private sealed record Target(string Key, DateTimeOffset LoadedAt, Uri? Root, int? Port);
    private readonly ConcurrentDictionary<Target, DashboardObservation> _latest = new();
    private readonly ConcurrentDictionary<string, byte> _checking = new(StringComparer.OrdinalIgnoreCase);

    private Target? Resolve(string key)
    {
        if (!auth.CurrentValue.Admin.Enabled || catalog is not PluginCatalog host ||
            host.GetMagpiePage(key) is not { HasDashboard: true } page ||
            host.Get(key) is not { State: "Active" } plugin) return null;
        var address = DashboardSettings.Destination(configuration, key);
        if (address is null) return page.DefaultPort.HasValue ? new(plugin.PluginKey, plugin.LoadedAt, null, page.DefaultPort) : null;
        return DashboardSettings.Parse(address) is { } root ? new(plugin.PluginKey, plugin.LoadedAt, root, null) : null;
    }

    internal DashboardObservation? Latest(string key)
        => Resolve(key) is { } target && _latest.TryGetValue(target, out var observation) ? observation : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        do
        {
            try { await RefreshAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Dashboard monitoring cycle failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RefreshAsync(CancellationToken token)
    {
        var active = configuration.GetSection(DashboardSettings.MonitoringSection).GetChildren()
            .Where(item => DashboardSettings.Monitoring(configuration, item.Key))
            .Select(item => Resolve(item.Key)).OfType<Target>().ToHashSet();
        foreach (var old in _latest.Keys.Where(target => !active.Contains(target)))
        {
            if (_latest.TryRemove(old, out _))
                await WriteLogAsync(old.Key, "已停止监测原看板", null, token);
        }

        await Parallel.ForEachAsync(active, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            async (target, cancellation) =>
            {
                if (_latest.TryGetValue(target, out var last) && DateTimeOffset.UtcNow - last.CheckedAt < TimeSpan.FromSeconds(30)) return;
                if (Resolve(target.Key) != target || !DashboardSettings.Monitoring(configuration, target.Key)) return;
                await CheckAsync(target, cancellation);
            });
    }

    internal async Task<DashboardObservation?> CheckNowAsync(string key, Uri? root, CancellationToken token)
    {
        var target = Resolve(key);
        if (target is null || target.Root != root) return null;
        return await CheckAsync(target, token);
    }

    private async Task<DashboardObservation?> CheckAsync(Target target, CancellationToken token)
    {
        if (!_checking.TryAdd(target.Key, 0)) return null;
        try
        {
            var started = Stopwatch.GetTimestamp();
            var health = await ProbeAsync(target, token);
            token.ThrowIfCancellationRequested();
            // 热重载期间旧地址的响应不能覆盖当前状态。
            if (Resolve(target.Key) != target) return null;
            var result = new DashboardObservation(health, DateTimeOffset.UtcNow, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (DashboardSettings.Monitoring(configuration, target.Key))
            {
                _latest.TryGetValue(target, out var previous);
                _latest[target] = result;
                if (previous?.Health != health)
                    await WriteLogAsync(target.Key, Describe(health), result, token);
            }
            return result;
        }
        finally { _checking.TryRemove(target.Key, out _); }
    }

    private async Task<DashboardHealth> ProbeAsync(Target target, CancellationToken token)
    {
        if (target.Port is { } port)
        {
            try
            {
                var listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(p => p.Port == port);
                return new(listening ? "listening" : "unbound", port);
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
            {
                return new("unavailable", port);
            }
        }
        using var client = clients.CreateClient("MagpieDashboard");
        client.Timeout = TimeSpan.FromSeconds(5);
        try
        {
            using var response = await client.GetAsync(target.Root, HttpCompletionOption.ResponseHeadersRead, token);
            var status = (int)response.StatusCode;
            if (status != 200) return new("httpError", Status: status);
            var html = string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase);
            return new(html ? "online" : "notHtml", Status: status);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new("timeout"); }
        catch (HttpRequestException) { return new("unreachable"); }
    }

    private static string Describe(DashboardHealth health) => health.State switch
    {
        "listening" => $"宿主端口 {health.Port} 已监听，服务身份未确认",
        "unbound" => $"宿主端口 {health.Port} 未监听",
        "unavailable" => "宿主无法读取端口监听状态",
        "online" => "看板首页可访问",
        "notHtml" => "看板首页格式不符",
        "httpError" => $"看板返回 HTTP {health.Status}",
        "timeout" => "看板连接超时",
        _ => "无法连接看板服务"
    };

    private async Task WriteLogAsync(string key, string message, DashboardObservation? result, CancellationToken token)
    {
        try
        {
            await logs.WriteAsync(new PluginLog
            {
                PluginKey = key, EventType = "dashboard.monitor", Message = message,
                Level = result?.Health.State is null or "online" or "listening" ? "Information" : "Warning",
                StatusCode = result?.Health.Status, DurationMs = result?.DurationMs
            }, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not write dashboard monitoring log for {PluginKey}", key);
        }
    }
}
