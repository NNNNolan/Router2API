using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Router.Contracts.Domain;
using Router.Contracts.Host;
using Router.Infrastructure.Persistence;

namespace Router.Infrastructure.Services;

/// <summary>基于 SqlSugar 的资源审计接收器。</summary>
public sealed class ResourceEventLogSink([Microsoft.Extensions.DependencyInjection.FromKeyedServices(SqlSugarDatabase.LogsKey)] SqlSugarDatabase database) : ILogSink<Router.Contracts.Host.ResourceEvent>
{
    public Task WriteAsync(Router.Contracts.Host.ResourceEvent item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        using var db = database.CreateClient();
        db.Insertable(new ResourceEventEntity
        {
            Id = item.Id,
            ResourceType = item.ResourceType,
            ResourceId = item.ResourceId,
            PluginKey = item.PluginKey,
            EventType = item.EventType,
            Error = item.Error,
            CreatedAtUtc = item.CreatedAt.UtcDateTime
        }).SplitTable().ExecuteCommand();
        return Task.CompletedTask;
    }
}

public enum RequestLogOutcome { Success, Failed, Cancelled }

/// <summary>持久化请求日志并提供最近审计记录。</summary>
public sealed class RequestLogStore([Microsoft.Extensions.DependencyInjection.FromKeyedServices(SqlSugarDatabase.LogsKey)] SqlSugarDatabase database) : ILogSink<RequestLog>, IRequestLogStore
{
    public Task WriteAsync(RequestLog item, CancellationToken cancellationToken = default)
        => WriteAsync(item, null, cancellationToken);

    /// <summary>将宿主统计元数据与原请求日志一次写入，插件日志契约保持不变。</summary>
    public Task WriteAsync(RequestLog item, UsageMetadata? usageMetadata, CancellationToken cancellationToken = default)
        => WriteObservedAsync(item, usageMetadata, null, cancellationToken);

    /// <summary>一次写入宿主观察数据；扩展只归宿主管理接口，不进入插件日志契约。</summary>
    public Task WriteObservedAsync(RequestLog item, UsageMetadata? usageMetadata, RequestObservation? observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        using var db = database.CreateClient();
        db.Insertable(new RequestLogEntity
        {
            Id = item.Id,
            TraceId = item.TraceId,
            Platform = item.Platform,
            Model = item.Model,
            Success = item.Success,
            Cancelled = item.Cancelled,
            StatusCode = item.StatusCode,
            DurationMs = item.DurationMs,
            TtfbMs = item.TtfbMs ?? 0,
            UsageJson = item.Usage is null ? null : JsonSerializer.Serialize(item.Usage),
            UsageMetadataJson = usageMetadata is null ? null : JsonSerializer.Serialize(usageMetadata),
            AttemptDetailsJson = item.AttemptDetails.Count == 0
                ? null
                : JsonSerializer.Serialize(item.AttemptDetails),
            PrivacyJson = observation?.Privacy is { } privacy ? JsonSerializer.Serialize(privacy) : null,
            TraceJson = observation is null ? null : JsonSerializer.Serialize(observation.Trace),
            Endpoint = observation?.Trace.Endpoint,
            CreatedAtUtc = item.CreatedAt.UtcDateTime
        }).SplitTable().ExecuteCommand();
        return Task.CompletedTask;
    }

    /// <summary>管理端返回原日志字段及宿主用量来源；旧日志的元数据保持为空。</summary>
    public Task<PagedResult<object>> QueryAdminAsync(RequestLogQuery query, CancellationToken cancellationToken = default)
        => QueryAdminAsync(query, null, cancellationToken);

    public async Task<PagedResult<object>> QueryAdminAsync(RequestLogQuery query, RequestLogOutcome? outcome,
        CancellationToken cancellationToken = default)
    {
        var page = await QueryAsync(query, outcome, cancellationToken);
        var ids = page.Items.Select(item => item.Id).ToArray();
        using var db = database.CreateClient();
        var metadata = ids.Length == 0 ? new Dictionary<string, string?>() : DailyLogTables.Query<RequestLogEntity>(db, query.FromUtc, query.ToUtc)
            .Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.UsageMetadataJson })
            .ToList()
            .ToDictionary(item => item.Id, item => item.UsageMetadataJson);
        var items = page.Items.Select(log => (object)new
        {
            log.Id, log.TraceId, log.Platform, log.Model, log.Success, log.Cancelled, log.StatusCode,
            log.DurationMs, log.TtfbMs, log.Usage, log.AttemptDetails, log.CreatedAt,
            usageMetadata = metadata.GetValueOrDefault(log.Id) is { } json ? JsonSerializer.Deserialize<UsageMetadata>(json) : null
        }).ToArray();
        return new(items, page.Page, page.PageSize, page.Total);
    }

    public Task<PagedResult<RequestLog>> QueryAsync(
        RequestLogQuery query,
        CancellationToken cancellationToken = default)
        => QueryAsync(query, null, cancellationToken);

    private Task<PagedResult<RequestLog>> QueryAsync(RequestLogQuery query, RequestLogOutcome? outcome,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var page = Math.Max(1, query.Page);
        var pageSize = query.PageSize is 20 or 50 or 100 ? query.PageSize : 20;
        using var db = database.CreateClient();
        var source = DailyLogTables.Query<RequestLogEntity>(db, query.FromUtc, query.ToUtc);
        if (query.FromUtc is { } from)
            source = source.Where(item => item.CreatedAtUtc >= from.UtcDateTime);
        if (query.ToUtc is { } to)
            source = source.Where(item => item.CreatedAtUtc < to.UtcDateTime);
        if (!string.IsNullOrWhiteSpace(query.Platform))
            source = source.Where(item => item.Platform == query.Platform);
        if (!string.IsNullOrWhiteSpace(query.Model))
            source = source.Where(item => item.Model == query.Model);
        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var keyword = query.Keyword.Trim();
            source = source.Where(item => item.TraceId.Contains(keyword) || item.Model!.Contains(keyword));
        }

        if (outcome == RequestLogOutcome.Cancelled)
            source = source.Where(item => item.Cancelled == true);
        else if (outcome.HasValue)
        {
            var success = outcome.Value == RequestLogOutcome.Success;
            source = source.Where(item => item.Success == success && (item.Cancelled == null || item.Cancelled == false));
        }
        var total = source.Count();
        var result = source.OrderByDescending(item => item.CreatedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList()
            .Select(item => new RequestLog
            {
                Id = item.Id,
                TraceId = item.TraceId,
                Platform = item.Platform,
                Model = item.Model,
                Success = item.Success,
                Cancelled = item.Cancelled ?? false,
                StatusCode = item.StatusCode,
                DurationMs = item.DurationMs,
                TtfbMs = item.TtfbMs,
                CreatedAt = new DateTimeOffset(item.CreatedAtUtc, TimeSpan.Zero),
                Usage = item.UsageJson is null ? null : JsonSerializer.Deserialize<Usage>(item.UsageJson),
                AttemptDetails = DeserializeAttemptDetails(item.AttemptDetailsJson)
            })
            .ToArray();
        return Task.FromResult(new PagedResult<RequestLog>(result, page, pageSize, total));
    }

    private static List<RequestAttemptDetail> DeserializeAttemptDetails(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<RequestAttemptDetail>>(value) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

public sealed class TaskLogStore([Microsoft.Extensions.DependencyInjection.FromKeyedServices(SqlSugarDatabase.LogsKey)] SqlSugarDatabase database) : ITaskLogStore
{
    public Task WriteAsync(TaskLog log, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(log);
        cancellationToken.ThrowIfCancellationRequested();
        using var db = database.CreateClient();
        db.Insertable(new TaskLogEntity
        {
            Id = log.Id,
            PluginKey = log.PluginKey,
            Platform = log.Platform,
            TaskName = log.TaskName,
            AccountId = log.AccountId,
            Status = log.Status,
            Message = log.Message,
            Error = log.Error,
            DetailsJson = log.DetailsJson,
            DurationMs = log.DurationMs,
            StartedAtUtc = log.StartedAt.UtcDateTime,
            FinishedAtUtc = log.FinishedAt?.UtcDateTime
        }).SplitTable().ExecuteCommand();
        return Task.CompletedTask;
    }

    public Task UpdateAsync(TaskLog log, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(log);
        cancellationToken.ThrowIfCancellationRequested();
        using var db = database.CreateClient();
        db.Updateable<TaskLogEntity>()
            .AS(db.SplitHelper<TaskLogEntity>().GetTableName(log.StartedAt.UtcDateTime))
            .SetColumns(entity => new TaskLogEntity
            {
                PluginKey = log.PluginKey,
                Platform = log.Platform,
                TaskName = log.TaskName,
                AccountId = log.AccountId,
                Status = log.Status,
                Message = log.Message,
                Error = log.Error,
                DetailsJson = log.DetailsJson,
                DurationMs = log.DurationMs,
                StartedAtUtc = log.StartedAt.UtcDateTime,
                FinishedAtUtc = log.FinishedAt.HasValue ? log.FinishedAt.Value.UtcDateTime : null
            })
            .Where(entity => entity.Id == log.Id)
            .ExecuteCommand();
        return Task.CompletedTask;
    }

    public Task<PagedResult<TaskLog>> QueryAsync(
        TaskLogQuery query,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var page = Math.Max(1, query.Page);
        var pageSize = query.PageSize is 20 or 50 or 100 ? query.PageSize : 20;
        using var db = database.CreateClient();
        var source = DailyLogTables.Query<TaskLogEntity>(db, query.FromUtc, query.ToUtc)
            .Where(item => item.AccountId != null);
        if (query.FromUtc is { } from) source = source.Where(item => item.StartedAtUtc >= from.UtcDateTime);
        if (query.ToUtc is { } to) source = source.Where(item => item.StartedAtUtc < to.UtcDateTime);
        if (!string.IsNullOrWhiteSpace(query.PluginKey)) source = source.Where(item => item.PluginKey == query.PluginKey);
        if (!string.IsNullOrWhiteSpace(query.Platform)) source = source.Where(item => item.Platform == query.Platform);
        if (!string.IsNullOrWhiteSpace(query.TaskName)) source = source.Where(item => item.TaskName == query.TaskName);
        if (!string.IsNullOrWhiteSpace(query.Status)) source = source.Where(item => item.Status == query.Status);
        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var keyword = query.Keyword.Trim();
            source = source.Where(item => item.PluginKey.Contains(keyword)
                || item.TaskName.Contains(keyword)
                || item.AccountId!.Contains(keyword)
                || item.Message!.Contains(keyword));
        }

        var total = source.Count();
        var items = source.OrderByDescending(item => item.StartedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList()
            .Select(item => new TaskLog
            {
                Id = item.Id,
                PluginKey = item.PluginKey,
                Platform = item.Platform,
                TaskName = item.TaskName,
                AccountId = item.AccountId,
                Status = item.Status,
                Message = item.Message,
                Error = item.Error,
                DetailsJson = item.DetailsJson,
                DurationMs = item.DurationMs,
                StartedAt = new DateTimeOffset(item.StartedAtUtc, TimeSpan.Zero),
                FinishedAt = item.FinishedAtUtc is { } finished
                    ? new DateTimeOffset(finished, TimeSpan.Zero)
                    : null
            })
            .ToArray();
        return Task.FromResult(new PagedResult<TaskLog>(items, page, pageSize, total));
    }
}

/// <summary>持久化插件执行明细，并供管理端按插件、事件和时间查询。</summary>
public sealed class PluginLogStore(
    [Microsoft.Extensions.DependencyInjection.FromKeyedServices(SqlSugarDatabase.LogsKey)] SqlSugarDatabase database,
    IOptionsMonitor<PluginLogOptions> options) : IPluginLogStore
{
    public Task WriteAsync(PluginLog log, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(log);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShouldPersist(log.Level, options.CurrentValue.MinimumPluginLogLevel))
            return Task.CompletedTask;
        using var db = database.CreateClient();
        db.Insertable(new PluginLogEntity
        {
            Id = log.Id,
            PluginKey = Limit(log.PluginKey, 128) ?? string.Empty,
            Platform = Limit(log.Platform, 128),
            Level = Limit(log.Level, 32) ?? "Information",
            EventType = Limit(log.EventType, 128) ?? "plugin",
            Message = Limit(Sanitize(log.Message), 512) ?? string.Empty,
            TraceId = Limit(log.TraceId, 64),
            TaskName = Limit(log.TaskName, 128),
            AccountId = Limit(log.AccountId, 64),
            Model = Limit(log.Model, 256),
            StatusCode = log.StatusCode,
            DurationMs = log.DurationMs,
            DetailsJson = Limit(Sanitize(log.DetailsJson), 16_384),
            CreatedAtUtc = log.CreatedAt.UtcDateTime
        }).SplitTable().ExecuteCommand();
        return Task.CompletedTask;
    }

    private static bool ShouldPersist(string? level, string? minimumLevel)
        => LevelValue(level) >= LevelValue(minimumLevel);

    private static int LevelValue(string? level)
        => level?.Trim().ToLowerInvariant() switch
        {
            "trace" => 0,
            "debug" => 1,
            "information" or "info" => 2,
            "warning" or "warn" => 3,
            "error" => 4,
            "critical" => 5,
            _ => 2
        };

    public Task<PagedResult<PluginLog>> QueryAsync(
        PluginLogQuery query,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var page = Math.Max(1, query.Page);
        var pageSize = query.PageSize is 20 or 50 or 100 ? query.PageSize : 20;
        using var db = database.CreateClient();
        var source = DailyLogTables.Query<PluginLogEntity>(db, query.FromUtc, query.ToUtc);
        if (query.FromUtc is { } from) source = source.Where(item => item.CreatedAtUtc >= from.UtcDateTime);
        if (query.ToUtc is { } to) source = source.Where(item => item.CreatedAtUtc < to.UtcDateTime);
        if (!string.IsNullOrWhiteSpace(query.PluginKey)) source = source.Where(item => item.PluginKey == query.PluginKey);
        if (!string.IsNullOrWhiteSpace(query.Platform)) source = source.Where(item => item.Platform == query.Platform);
        if (!string.IsNullOrWhiteSpace(query.TaskName)) source = source.Where(item => item.TaskName == query.TaskName);
        if (!string.IsNullOrWhiteSpace(query.Level)) source = source.Where(item => item.Level == query.Level);
        if (!string.IsNullOrWhiteSpace(query.EventType)) source = source.Where(item => item.EventType == query.EventType);
        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var keyword = query.Keyword.Trim();
            source = source.Where(item => item.Message.Contains(keyword)
                || item.PluginKey.Contains(keyword)
                || item.EventType.Contains(keyword)
                || item.TraceId!.Contains(keyword));
        }

        var total = source.Count();
        var items = source.OrderByDescending(item => item.CreatedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList()
            .Select(item => new PluginLog
            {
                Id = item.Id,
                PluginKey = item.PluginKey,
                Platform = item.Platform,
                Level = item.Level,
                EventType = item.EventType,
                Message = item.Message,
                TraceId = item.TraceId,
                TaskName = item.TaskName,
                AccountId = item.AccountId,
                Model = item.Model,
                StatusCode = item.StatusCode,
                DurationMs = item.DurationMs,
                DetailsJson = item.DetailsJson,
                CreatedAt = new DateTimeOffset(item.CreatedAtUtc, TimeSpan.Zero)
            })
            .ToArray();
        return Task.FromResult(new PagedResult<PluginLog>(items, page, pageSize, total));
    }

    private static string? Limit(string? value, int maxLength)
        => value is null ? null : value.Length <= maxLength ? value : value[..maxLength];

    private static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var sanitized = Regex.Replace(
            value,
            @"(?i)(authorization|api[-_]?key|access[-_]?token|refresh[-_]?token|id[-_]?token|cookie|password)(\s*[:=]\s*)([^,\s}\]]+)",
            "$1$2[REDACTED]");
        return Regex.Replace(
            sanitized,
            @"(?i)(bearer\s+)[A-Za-z0-9._~+/=-]+",
            "$1[REDACTED]");
    }
}

/// <summary>统一清理请求、资源、任务、插件和用量日志。</summary>
public sealed class LogRetentionStore([Microsoft.Extensions.DependencyInjection.FromKeyedServices(SqlSugarDatabase.LogsKey)] SqlSugarDatabase database, LogMaintenanceGate gate) : ILogRetentionStore
{
    public async Task<int> DeleteBeforeAsync(
        DateTimeOffset cutoffUtc,
        CancellationToken cancellationToken = default)
    {
        await gate.Semaphore.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cutoff = cutoffUtc.UtcDateTime;
            var deleted = 0;
            using var db = database.CreateClient();
            deleted += DailyLogTables.DeleteBefore<RequestLogEntity>(db, cutoffUtc, nameof(RequestLogEntity.CreatedAtUtc));
            deleted += DailyLogTables.DeleteBefore<ResourceEventEntity>(db, cutoffUtc, nameof(ResourceEventEntity.CreatedAtUtc));
            deleted += DailyLogTables.DeleteBefore<TaskLogEntity>(db, cutoffUtc, nameof(TaskLogEntity.StartedAtUtc));
            deleted += DailyLogTables.DeleteBefore<PluginLogEntity>(db, cutoffUtc, nameof(PluginLogEntity.CreatedAtUtc));
            deleted += db.Deleteable<UsageBucketEntity>().Where(item => item.Day < cutoff.Date).ExecuteCommand();
            return deleted;
        }
        finally { gate.Semaphore.Release(); }
    }
}
