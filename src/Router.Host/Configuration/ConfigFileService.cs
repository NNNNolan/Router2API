using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Router.Infrastructure.Persistence;
using Router.Host.Security;
using Router.Host.Plugins;
using Router.Host.Plugins.Magpie;
using Router.Contracts.Host;
using Router.Infrastructure.Services.Privacy;

namespace Router.Host.Configuration;

public interface IConfigFileService
{
    string FilePath { get; }
    ConfigSnapshot Get();
    void EnsureCreated();
    Task<ConfigSnapshot> SaveAsync(ConfigUpdateRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// 管理启动目录下的 Config/Config.json。
/// 配置源顺序由 Program 保证：Config.json > User Secrets > ROUTER2API_ 环境变量。
/// </summary>
public sealed class ConfigFileService(
    IConfiguration configuration,
    IOptionsMonitor<AuthOptions> auth,
    IOptionsMonitor<DatabaseOptions> database,
    IOptionsMonitor<RedisOptions> redis,
    IOptionsMonitor<LogRetentionOptions> retention,
    IOptionsMonitor<PluginLogOptions> pluginLogs,
    ApiKeyService apiKeys,
    ILogger<ConfigFileService> logger,
    IOptionsMonitor<AppearanceOptions> appearance,
    IOptionsMonitor<PrivacyOptions>? privacy = null) : IConfigFileService, IDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private const string PluginOrderSection = "Plugins:Order";
    public void Dispose() => _writeGate.Dispose();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public string FilePath { get; init; } = Path.Combine(
        Directory.GetCurrentDirectory(),
        "Config",
        "Config.json");

    public ConfigSnapshot Get()
    {
        var magpie = MagpieBun.Status(configuration);
        return new(
            FilePath,
            File.Exists(FilePath),
            File.Exists(FilePath) ? "Config.json（最高优先级）" : "用户机密 > ROUTER2API_ 环境变量",
            new ConfigAuthSnapshot(
                auth.CurrentValue.Admin.Enabled,
                auth.CurrentValue.Admin.SessionLifetimeHours,
                auth.CurrentValue.Admin.Users.Count,
                auth.CurrentValue.ApiKey.Enabled,
                apiKeys.Masked(),
                !string.IsNullOrWhiteSpace(apiKeys.Current)),
            new ConfigDatabaseSnapshot(database.CurrentValue.Path, database.CurrentValue.GetLogPath()),
            new ConfigRedisSnapshot(redis.CurrentValue.ConnectionString, redis.CurrentValue.InstanceName),
            new ConfigLoggingSnapshot(
                retention.CurrentValue.DataRetentionDays,
                retention.CurrentValue.CleanupCron,
                pluginLogs.CurrentValue.MinimumPluginLogLevel),
            new ConfigAppearanceSnapshot(appearance.CurrentValue.Theme, appearance.CurrentValue.ColorMode),
            new ConfigMagpieSnapshot(
                magpie.BunPath,
                magpie.ResolvedPath,
                magpie.DownloadVersion,
                magpie.Error,
                MagpieCheckinSchedule.ConfiguredValue(configuration)));
    }

    internal static string[] ReadPluginOrder(IConfiguration configuration)
        => configuration.GetSection(PluginOrderSection).GetChildren()
            .Select(child => (Index: int.TryParse(child.Key, out var index) ? index : int.MaxValue, child.Value))
            .OrderBy(item => item.Index)
            .Select(item => item.Value?.Trim())
            .Where(key => !string.IsNullOrEmpty(key))
            .Cast<string>()
            .ToArray();

    public void EnsureCreated()
    {
        if (File.Exists(FilePath)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        WriteJson(BuildInitialDocument());
        ReloadConfiguration();
        logger.LogInformation("created configuration file at {ConfigPath}; precedence is Config.json > user secrets > environment", FilePath);
    }

    public async Task<ConfigSnapshot> SaveAsync(
        ConfigUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        // 所有管理员设置走同一写入门；独立护栏页面不能覆盖另一个页面刚保存的配置。
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
        if (request.Privacy is { } privacyUpdate) PrivacyPolicy.Build(privacyUpdate);

        if (request.Appearance is { } appearanceUpdate)
        {
            if (appearanceUpdate.Theme is null && appearanceUpdate.ColorMode is null)
                throw new ArgumentException("请指定主题或明暗模式。", nameof(request));
            if (appearanceUpdate.Theme is not null && !AppearanceOptions.IsSupported(appearanceUpdate.Theme))
                throw new ArgumentException("主题只能是 default（蓝色）或 minimal（黑白极简）。", nameof(request));
            if (appearanceUpdate.ColorMode is not null && !AppearanceOptions.IsSupportedColorMode(appearanceUpdate.ColorMode))
                throw new ArgumentException("明暗模式只能是 light（日间）或 dark（黑夜）。", nameof(request));
        }

        if (request.Auth is not null)
        {
            if (request.Auth.SessionLifetimeHours is < 1 or > 168)
                throw new ArgumentOutOfRangeException(nameof(request), "管理员会话时长必须在 1 到 168 小时之间。");
            if (request.Auth.ApiKey?.Key?.Length > 256)
                throw new ArgumentOutOfRangeException(nameof(request), "API Key 长度不能超过 256 个字符。");
        }

        if (request.Logging is not null)
        {
            if (request.Logging.DataRetentionDays is < 1 or > 3650)
                throw new ArgumentOutOfRangeException(nameof(request), "日志保留天数必须在 1 到 3650 天之间。");
            if (string.IsNullOrWhiteSpace(request.Logging.CleanupCron))
                throw new ArgumentException("日志清理 Cron 不能为空。", nameof(request));
            if (!PluginLogOptions.IsSupportedLevel(request.Logging.MinimumPluginLogLevel))
                throw new ArgumentException("插件日志最低等级只能是 Debug、Information、Warning 或 Error。", nameof(request));
        }

        JsonArray? pluginOrder = null;
        if (request.PluginOrder is { } orderUpdate)
        {
            if (orderUpdate.Keys is null) throw new ArgumentException("请提供插件顺序列表。", nameof(request));
            if (orderUpdate.Keys.Count > 512) throw new ArgumentException("插件顺序列表不能超过 512 项。", nameof(request));
            pluginOrder = new JsonArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in orderUpdate.Keys)
            {
                var key = raw?.Trim() ?? "";
                if (!PluginCatalog.SafePluginKey(key))
                    throw new ArgumentException("插件顺序包含无效的插件 ID。", nameof(request));
                if (seen.Add(key)) pluginOrder.Add(key);
            }
        }

        var root = ReadDocument();
        if (pluginOrder is not null)
            GetOrCreateObject(root, "Plugins")["Order"] = pluginOrder;
        if (request.Dashboard is { } update)
        {
            var current = DashboardSettings.Destination(configuration, update.PluginKey);
            if (DashboardSettings.Revision(current) != update.Revision)
                throw new InvalidOperationException("看板转发已被其他管理员修改，请刷新后重试。");
            var magpie = GetOrCreateObject(GetOrCreateObject(root, "Plugins"), "Magpie");
            // 空值覆盖同名环境变量，避免停用后重新启用容器中的默认映射。
            if (update.Address is not null)
                GetOrCreateObject(magpie, "Dashboards")[update.PluginKey] = update.Address;
            if (update.Monitoring.HasValue || update.Address == "")
                GetOrCreateObject(magpie, "DashboardMonitoring")[update.PluginKey] = update.Monitoring ?? false;
        }
        if (request.Magpie is { } magpieUpdate)
        {
            var magpie = GetOrCreateObject(GetOrCreateObject(root, "Plugins"), "Magpie");
            if (magpieUpdate.BunPath is { } bunPath)
            {
                bunPath = bunPath.Trim();
                if (bunPath.Length > 0 && MagpieBun.Validate(bunPath) is { } error) throw new ArgumentException(error, nameof(request));
                magpie["BunPath"] = bunPath;
            }
            if (magpieUpdate.CheckinStartTime is { } checkinStartTime)
                magpie["CheckinStartTime"] = MagpieCheckinSchedule.Normalize(checkinStartTime);
        }
        if (request.Auth is { } authUpdate)
        {
            var authNode = GetOrCreateObject(root, "Auth");
            var adminNode = GetOrCreateObject(authNode, "Admin");
            if (authUpdate.Enabled is { } adminEnabled) adminNode["Enabled"] = adminEnabled;
            if (authUpdate.SessionLifetimeHours is { } sessionHours) adminNode["SessionLifetimeHours"] = sessionHours;

            if (authUpdate.ApiKey is { } apiKeyUpdate)
            {
                var apiKeyNode = GetOrCreateObject(authNode, "ApiKey");
                if (apiKeyUpdate.Enabled is { } apiKeyEnabled) apiKeyNode["Enabled"] = apiKeyEnabled;
                if (!string.IsNullOrWhiteSpace(apiKeyUpdate.Key)) apiKeyNode["Key"] = apiKeyUpdate.Key.Trim();
            }
        }

        if (request.Database is { } databaseUpdate)
        {
            var businessPath = string.IsNullOrWhiteSpace(databaseUpdate.Path) ? database.CurrentValue.Path : databaseUpdate.Path.Trim();
            var logPath = databaseUpdate.LogPath is null ? database.CurrentValue.LogPath : databaseUpdate.LogPath.Trim();
            var candidate = new DatabaseOptions { Path = businessPath, LogPath = logPath };
            if (string.Equals(Path.GetFullPath(businessPath), candidate.GetLogPath(),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("业务数据库和日志数据库路径必须不同。", nameof(request));

            var databaseNode = GetOrCreateObject(root, "Database");
            if (!string.IsNullOrWhiteSpace(databaseUpdate.Path)) databaseNode["Path"] = databaseUpdate.Path.Trim();
            if (databaseUpdate.LogPath is not null)
                databaseNode["LogPath"] = string.IsNullOrWhiteSpace(databaseUpdate.LogPath) ? null : databaseUpdate.LogPath.Trim();
        }

        if (request.Redis is { } redisUpdate)
        {
            var redisNode = GetOrCreateObject(root, "Redis");
            if (!string.IsNullOrWhiteSpace(redisUpdate.ConnectionString))
                redisNode["ConnectionString"] = redisUpdate.ConnectionString.Trim();
            if (redisUpdate.InstanceName is not null)
                redisNode["InstanceName"] = redisUpdate.InstanceName.Trim();
        }

        if (request.Logging is { } loggingUpdate)
        {
            var loggingNode = GetOrCreateObject(root, "Logging");
            loggingNode["DataRetentionDays"] = loggingUpdate.DataRetentionDays;
            loggingNode["CleanupCron"] = loggingUpdate.CleanupCron.Trim();
            loggingNode["MinimumPluginLogLevel"] = loggingUpdate.MinimumPluginLogLevel;
        }

        if (request.Appearance is { } appearanceSettings)
        {
            var appearanceNode = GetOrCreateObject(root, "Appearance");
            if (appearanceSettings.Theme is not null) appearanceNode["Theme"] = appearanceSettings.Theme;
            if (appearanceSettings.ColorMode is not null) appearanceNode["ColorMode"] = appearanceSettings.ColorMode;
        }
        if (request.Privacy is { } privacySettings)
            root["Privacy"] = JsonSerializer.SerializeToNode(privacySettings);

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        WriteJson(root);
        ReloadConfiguration();
        return Get();
        }
        finally { _writeGate.Release(); }
    }

    private JsonObject BuildInitialDocument()
        => new()
        {
            ["Database"] = new JsonObject { ["Path"] = database.CurrentValue.Path, ["LogPath"] = database.CurrentValue.LogPath },
            ["Redis"] = new JsonObject
            {
                ["ConnectionString"] = redis.CurrentValue.ConnectionString,
                ["InstanceName"] = redis.CurrentValue.InstanceName
            },
            ["Auth"] = new JsonObject
            {
                ["Admin"] = new JsonObject
                {
                    ["Enabled"] = auth.CurrentValue.Admin.Enabled,
                    ["SessionLifetimeHours"] = auth.CurrentValue.Admin.SessionLifetimeHours
                },
                ["ApiKey"] = new JsonObject { ["Enabled"] = auth.CurrentValue.ApiKey.Enabled }
            },
            ["Logging"] = new JsonObject
            {
                ["DataRetentionDays"] = retention.CurrentValue.DataRetentionDays,
                ["CleanupCron"] = retention.CurrentValue.CleanupCron,
                ["MinimumPluginLogLevel"] = pluginLogs.CurrentValue.MinimumPluginLogLevel
            },
            ["Appearance"] = new JsonObject { ["Theme"] = appearance.CurrentValue.Theme, ["ColorMode"] = appearance.CurrentValue.ColorMode },
            ["Privacy"] = JsonSerializer.SerializeToNode(privacy?.CurrentValue ?? new PrivacyOptions())
        };

    private JsonObject ReadDocument()
    {
        if (!File.Exists(FilePath)) return new JsonObject();
        try
        {
            return JsonNode.Parse(File.ReadAllText(FilePath), new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject ?? new JsonObject();
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("配置文件格式无效：" + FilePath, exception);
        }
    }

    private void WriteJson(JsonObject root)
    {
        var temporaryPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporaryPath, root.ToJsonString(JsonOptions));
        File.Move(temporaryPath, FilePath, true);
    }

    private void ReloadConfiguration()
    {
        if (configuration is IConfigurationRoot root)
            root.Reload();
    }

    private static JsonObject GetOrCreateObject(JsonObject root, string propertyName)
    {
        if (root[propertyName] is JsonObject existing) return existing;
        var created = new JsonObject();
        root[propertyName] = created;
        return created;
    }
}

public sealed record ConfigSnapshot(
    string ConfigPath,
    bool FileExists,
    string Source,
    ConfigAuthSnapshot Auth,
    ConfigDatabaseSnapshot Database,
    ConfigRedisSnapshot Redis,
    ConfigLoggingSnapshot Logging,
    ConfigAppearanceSnapshot Appearance,
    ConfigMagpieSnapshot Magpie);

public sealed record ConfigMagpieUpdate(string? BunPath = null, string? CheckinStartTime = null);

public sealed record ConfigMagpieSnapshot(
    string BunPath,
    string? ResolvedPath,
    string? DownloadVersion,
    string? Error,
    string CheckinStartTime);

public sealed record ConfigPluginOrderUpdate(IReadOnlyList<string>? Keys);

public sealed record ConfigAuthSnapshot(
    bool AdminEnabled,
    int SessionLifetimeHours,
    int AdministratorCount,
    bool ApiKeyEnabled,
    string ApiKeyPreview,
    bool ApiKeyConfigured);

public sealed record ConfigDatabaseSnapshot(string Path, string LogPath);

public sealed record ConfigRedisSnapshot(string ConnectionString, string InstanceName);

public sealed record ConfigLoggingSnapshot(int DataRetentionDays, string CleanupCron, string MinimumPluginLogLevel);

/// <summary>允许前端读取的主题设置，不包含宿主配置的其他内容。</summary>
public sealed record ConfigAppearanceSnapshot(string Theme, string ColorMode = "light");

public sealed class ConfigUpdateRequest
{
    internal DashboardUpdate? Dashboard { get; init; }
    public ConfigMagpieUpdate? Magpie { get; init; }
    public ConfigAuthUpdate? Auth { get; init; }
    public ConfigDatabaseUpdate? Database { get; init; }
    public ConfigRedisUpdate? Redis { get; init; }
    public ConfigLoggingUpdate? Logging { get; init; }
    /// <summary>可选的界面主题变更；省略时保留已有设置。</summary>
    public ConfigAppearanceUpdate? Appearance { get; init; }
    /// <summary>插件管理页的已安装插件展示顺序；省略时保持已有配置。</summary>
    public ConfigPluginOrderUpdate? PluginOrder { get; init; }
    /// <summary>护栏设置完整快照；省略时保持已有配置。</summary>
    public PrivacyOptions? Privacy { get; init; }
}

/// <summary>管理员保存的界面主题标识，由宿主校验允许列表。</summary>
public sealed class ConfigAppearanceUpdate
{
    /// <summary>可选的主题变更，省略时保留当前主题。</summary>
    public string? Theme { get; init; }
    /// <summary>可选的明暗模式变更，省略时保留当前模式。</summary>
    public string? ColorMode { get; init; }
}

public sealed class ConfigAuthUpdate
{
    public bool? Enabled { get; init; }
    public int? SessionLifetimeHours { get; init; }
    public ConfigApiKeyUpdate? ApiKey { get; init; }
}

public sealed class ConfigApiKeyUpdate
{
    public bool? Enabled { get; init; }
    public string? Key { get; init; }
}

public sealed class ConfigDatabaseUpdate
{
    public string? Path { get; init; }
    public string? LogPath { get; init; }
}

public sealed class ConfigRedisUpdate
{
    public string? ConnectionString { get; init; }
    public string? InstanceName { get; init; }
}

public sealed class ConfigLoggingUpdate
{
    public int DataRetentionDays { get; init; } = 30;
    public string CleanupCron { get; init; } = "0 0 3 * * *";
    public string MinimumPluginLogLevel { get; init; } = "Information";
}
