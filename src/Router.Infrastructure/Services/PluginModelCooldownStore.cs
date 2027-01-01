using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Router.Contracts.Host;

namespace Router.Infrastructure.Services;

internal interface IPluginModelCooldownTerminal
{
    bool SupportsModelCooldown => true;
}

/// <summary>按插件、平台、模型和账号隔离的短期冷却，不改变账号本身的可用状态。</summary>
public sealed class PluginModelCooldownStore(
    ISharedKeyValueStore shared,
    ILogger<PluginModelCooldownStore> logger)
{
    private const int MaxLocalEntries = 10_000;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _local = new(StringComparer.Ordinal);

    internal async Task SetAsync(
        string pluginKey,
        string platform,
        string model,
        string accountId,
        DateTimeOffset until,
        string reason,
        CancellationToken cancellationToken)
    {
        if (until <= DateTimeOffset.UtcNow) return;
        var key = Key(pluginKey, platform, model, accountId);
        SetLocal(key, until);
        Prune();
        if (!shared.IsConfigured) return;
        try
        {
            await shared.SetExpiryIfLaterAsync(key, until, reason, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Model cooldown shared-state write failed plugin={PluginKey} platform={Platform} error={ErrorType}",
                pluginKey, platform, exception.GetType().Name);
        }
    }

    internal async Task<IReadOnlyList<DateTimeOffset?>> GetExpiriesAsync(
        string pluginKey,
        string platform,
        string model,
        IReadOnlyList<string> accountIds,
        CancellationToken cancellationToken)
    {
        var keys = accountIds.Select(accountId => Key(pluginKey, platform, model, accountId)).ToArray();
        var expiries = keys.Select(key => _local.TryGetValue(key, out var until) ? until : (DateTimeOffset?)null).ToArray();
        if (keys.Length == 0 || !shared.IsConfigured) return expiries;

        IReadOnlyList<DateTimeOffset?> sharedExpiries;
        try
        {
            sharedExpiries = shared is RedisKeyValueStore redis
                ? await redis.GetExpiryBatchAsync(keys, cancellationToken)
                : await GetFallbackExpiriesAsync(keys, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Model cooldown shared-state read failed plugin={PluginKey} platform={Platform} error={ErrorType}",
                pluginKey, platform, exception.GetType().Name);
            return expiries;
        }

        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < keys.Length; index++)
            if (sharedExpiries[index] is { } until && until > now)
            {
                SetLocal(keys[index], until);
                if (expiries[index] is null || expiries[index] < until) expiries[index] = until;
            }
        Prune();
        return expiries;
    }

    private async Task<IReadOnlyList<DateTimeOffset?>> GetFallbackExpiriesAsync(
        string[] keys,
        CancellationToken cancellationToken)
    {
        var expiries = new DateTimeOffset?[keys.Length];
        for (var start = 0; start < keys.Length; start += 16)
        {
            var count = Math.Min(16, keys.Length - start);
            var batch = await Task.WhenAll(Enumerable.Range(start, count).Select(index =>
                shared.GetExpiryAsync(keys[index], cancellationToken)));
            Array.Copy(batch, 0, expiries, start, count);
        }
        return expiries;
    }

    private void SetLocal(string key, DateTimeOffset until) =>
        _local.AddOrUpdate(key, until, (_, current) => current >= until ? current : until);

    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var item in _local)
            if (item.Value <= now) RemoveIfSame(item);
        if (_local.Count <= MaxLocalEntries) return;
        foreach (var item in _local.OrderBy(item => item.Value).Take(_local.Count - MaxLocalEntries))
            RemoveIfSame(item);
    }

    private void RemoveIfSame(KeyValuePair<string, DateTimeOffset> item) =>
        ((ICollection<KeyValuePair<string, DateTimeOffset>>)_local).Remove(item);

    private static string Key(string pluginKey, string platform, string model, string accountId)
    {
        var value = $"{pluginKey}\n{platform}\n{model}\n{accountId}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return $"model:cooldown:{hash}";
    }
}
