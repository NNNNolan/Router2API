using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Options;
using Router.Contracts.Domain;
using Router.Contracts.Host;
using Router.Contracts.Pipeline;
using Router.Contracts.Plugins;
using Router.Host.Plugins.JavaScript;
using Router.Host.Security;
using Router.Infrastructure.Services;

namespace Router.Host.Plugins;

internal sealed record PluginReloadResult(string PluginKey, string Outcome, string? ActiveVersion, string? Reason);

/// <summary>发现、激活、排空并卸载可回收插件。</summary>
public sealed partial class PluginCatalog(
    IPlatformRegistry platforms,
    IModelCatalog modelCatalog,
    IPluginHostFactory hostFactory,
    IPluginPolicyRegistry policyRegistry,
    AdminAuthService adminAuth,
    ApiKeyService apiKeys,
    IPluginLogSink pluginLogs,
    ILogger<PluginCatalog> logger,
    IOptions<PluginExecutionOptions> executionOptions,
    PluginModelCooldownStore modelCooldowns,
    IConfiguration? configuration = null,
    IAccountService? accounts = null,
    ITaskLogStore? taskLogs = null) : IPluginCatalog, IAsyncDisposable
{
    private const int MaxPluginRequestBodyBytes = 1_048_576;
    private readonly PluginExecutionOptions _execution = executionOptions.Value;
    private readonly IAccountService? _accounts = accounts;
    private readonly ITaskLogStore? _taskLogs = taskLogs;
    private readonly PluginModelCooldownStore _modelCooldowns = modelCooldowns;
    private readonly IPluginPackageLoader[] _loaders = [new JintPackageLoader(hostFactory), new Magpie.MagpiePageLoader(), new DotNetPackageLoader(hostFactory)];
    private readonly ConcurrentDictionary<string, RuntimePlugin> _plugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private readonly string _pluginRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
    internal string PluginRoot => _pluginRoot;
    private string DisabledPluginRoot => Path.Combine(_pluginRoot, ".disabled");
    private string SubscriptionRoot => Path.Combine(_pluginRoot, ".subscription");
    private int _endpointsMapped;
    private int _stagingInitialized;
    private bool _disposed;

    public IReadOnlyList<PluginDescriptor> All
        => _plugins.Values
            .Select(plugin => plugin.ToDescriptor())
            .OrderBy(plugin => plugin.Name)
            .ToArray();

    public PluginDescriptor? Get(string pluginKey)
        => _plugins.TryGetValue(pluginKey, out var plugin) ? plugin.ToDescriptor() : null;

    public PluginMainPage? GetMainPage(string pluginKey)
        => _plugins.TryGetValue(pluginKey, out var plugin) && plugin.Package?.MagpiePage is null ? plugin.MainPage : null;

    internal Magpie.MagpiePage? GetMagpiePage(string pluginKey)
        => _plugins.TryGetValue(pluginKey, out var plugin) && plugin.Descriptor.State == "Active" ? plugin.Package?.MagpiePage : null;

    internal static bool IsMagpiePlatform(IPlatformTerminal terminal) => terminal is TrackedTerminal { IsMagpie: true };

    internal static IReadOnlyList<string> GetDeclaredCredentialKinds(IPlatformTerminal terminal) => terminal switch
    {
        TrackedTerminal tracked => tracked.CredentialKinds,
        JsPlatformTerminal js => js.Manifest.Platform.HasDeclaredCredentialKinds ? js.Manifest.Platform.CredentialKinds : [],
        _ => terminal.GetType().GetCustomAttributes<CredentialSchemaAttribute>().Select(schema => schema.Kind.ToString()).Distinct().ToArray()
    };

    public async Task InstallPackageAsync(PluginReleaseEntry entry, string packageDirectory, CancellationToken cancellationToken,
        bool activate = false)
    {
        var pluginKey = entry.Id;
        if (!SafePluginKey(pluginKey)) throw new ArgumentException("Invalid plugin key.", nameof(entry));
        await EnterCatalogAsync(cancellationToken);
        try
        {
            if (entry.Runtime == "magpie-page") Magpie.MagpieManifest.RemoveHostEntries(packageDirectory);
            Directory.CreateDirectory(_pluginRoot);
            CleanStaleStagingOnStartup();
            var target = Path.Combine(_pluginRoot, pluginKey);
            var backup = Path.Combine(_pluginRoot, ".backup", pluginKey + "-" + Guid.NewGuid().ToString("N"));
            var previous = _plugins.TryGetValue(pluginKey, out var old) ? old : null;
            if (previous is not null && previous.Descriptor.Runtime != entry.Runtime &&
                (previous.Descriptor.Runtime is "magpie" or "magpie-page" || entry.Runtime is "magpie" or "magpie-page"))
                throw new InvalidOperationException("该插件 ID 已属于其他运行时。");
            var previousDescriptor = previous?.Descriptor;
            var disabledMarker = Path.Combine(DisabledPluginRoot, pluginKey + ".disabled");
            var wasDisabled = File.Exists(disabledMarker);
            var savedDisabledMarker = wasDisabled && activate
                ? await File.ReadAllTextAsync(disabledMarker, cancellationToken) : null;
            if (Directory.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                await MovePackageAsync(target, backup, cancellationToken);
            }
            try
            {
                await MovePackageAsync(packageDirectory, target, cancellationToken);
                if (savedDisabledMarker is not null) File.Delete(disabledMarker);
                if (wasDisabled && !activate)
                {
                    await KeepDisabledAsync(pluginKey, target, cancellationToken);
                    var disabled = _plugins[pluginKey];
                    if (disabled.Descriptor.State != "Disabled")
                        throw new InvalidOperationException("Plugin is busy; previous package restored.");
                    disabled.Descriptor = disabled.Descriptor with
                    {
                        Name = entry.Name,
                        Version = entry.Version,
                        Description = entry.Description,
                        Runtime = entry.Runtime,
                        State = "Disabled",
                        DirectoryPath = target
                    };
                    await File.WriteAllTextAsync(Path.Combine(DisabledPluginRoot, pluginKey + ".disabled"),
                        JsonSerializer.Serialize(disabled.Descriptor), cancellationToken);
                }
                else if (await LoadDirectoryAsync(pluginKey, target, cancellationToken) is { } error)
                    throw new InvalidOperationException(error);
            }
            catch
            {
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                if (Directory.Exists(backup)) await MovePackageAsync(backup, target, CancellationToken.None);
                if (savedDisabledMarker is not null)
                    await File.WriteAllTextAsync(disabledMarker, savedDisabledMarker, CancellationToken.None);
                if (previous is null) _plugins.TryRemove(pluginKey, out _);
                else
                {
                    var previousWasUnloaded = previous.Descriptor.State == "Unloaded";
                    previous.Descriptor = previousDescriptor!;
                    _plugins[pluginKey] = previous;
                    if (previousDescriptor!.State == "Active" && previousWasUnloaded)
                    {
                        _plugins.TryRemove(pluginKey, out _);
                        await LoadDirectoryAsync(pluginKey, target, CancellationToken.None);
                    }
                }
                throw;
            }
            if (IsMagpiePackageDirectory(target))
                await WriteMagpieProjectionAsync(null, cancellationToken);
            try { if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { logger.LogWarning(exception, "failed to delete plugin backup path={Path}", backup); }
        }
        finally { _reloadLock.Release(); }
    }

    private static async Task MovePackageAsync(string source, string target, CancellationToken token)
    {
        // Windows 上新解压的文件可能仍被短暂占用。仅在移动尚未发生时重试，持续占用则交给调用方回滚。
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                Directory.Move(source, target);
                return;
            }
            catch (IOException e) when (OperatingSystem.IsWindows() && attempt < 4 && (e.HResult & 0xffff) is 5 or 32
                && Directory.Exists(source) && !Directory.Exists(target))
            {
                await Task.Delay(25 << attempt, token);
            }
        }
    }

    public async Task<bool> RemovePackageAsync(string pluginKey, CancellationToken cancellationToken)
    {
        if (!SafePluginKey(pluginKey)) return false;
        await EnterCatalogAsync(cancellationToken);
        try
        {
            var directory = Path.Combine(_pluginRoot, pluginKey);
            if (!Directory.Exists(directory)) return false;
            var magpie = IsMagpiePackageDirectory(directory);
            var removed = Path.Combine(_pluginRoot, ".removed", pluginKey + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(removed)!);
            await MovePackageAsync(directory, removed, cancellationToken);
            try
            {
                if (_plugins.TryGetValue(pluginKey, out var plugin)
                    && !await DrainAndUnloadAsync(plugin, cancellationToken))
                    throw new InvalidOperationException("Plugin is busy; removal failed.");
                if (File.Exists(Path.Combine(DisabledPluginRoot, pluginKey + ".disabled")))
                    File.Delete(Path.Combine(DisabledPluginRoot, pluginKey + ".disabled"));
                _plugins.TryRemove(pluginKey, out _);
                if (magpie) await WriteMagpieProjectionAsync(null, cancellationToken);
            }
            catch
            {
                await MovePackageAsync(removed, directory, CancellationToken.None);
                throw;
            }
            try { Directory.Delete(removed, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { logger.LogWarning(exception, "failed to delete removed plugin path={Path}", removed); }
            return true;
        }
        finally { _reloadLock.Release(); }
    }

    internal static bool SafePluginKey(string value)
        => !string.IsNullOrEmpty(value) && value.Length <= 64
            && value[0] is >= 'a' and <= 'z' or >= '0' and <= '9'
            && value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.');

    public async Task<PluginDescriptor?> SetEnabledAsync(
        string pluginKey,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        await EnterCatalogAsync(cancellationToken);
        try
        {
            if (!_plugins.TryGetValue(pluginKey, out var plugin)) return null;

            var pluginName = plugin.Descriptor.PluginKey;
            var sourceDirectory = Path.Combine(_pluginRoot, pluginName);
            if (!Directory.Exists(sourceDirectory)) return null;
            var magpie = IsMagpiePackageDirectory(sourceDirectory);

            var disabledMarker = Path.Combine(DisabledPluginRoot, pluginName + ".disabled");
            if (enabled)
            {
                if (plugin.Descriptor.State == "Active")
                {
                    File.Delete(disabledMarker);
                    if (magpie) await WriteMagpieProjectionAsync(null, cancellationToken);
                    return plugin.ToDescriptor();
                }

                await LoadDirectoryAsync(pluginName, sourceDirectory, cancellationToken);
                if (_plugins.TryGetValue(pluginName, out var loaded)
                    && loaded.Descriptor.State == "Active")
                    File.Delete(disabledMarker);
                if (magpie) await WriteMagpieProjectionAsync(null, cancellationToken);
                return _plugins.TryGetValue(pluginName, out loaded) ? loaded.ToDescriptor() : null;
            }

            Directory.CreateDirectory(DisabledPluginRoot);
            await File.WriteAllTextAsync(disabledMarker, pluginName, cancellationToken);
            try
            {
                if (plugin.Descriptor.State == "Active" && !await DrainAndUnloadAsync(plugin, cancellationToken))
                {
                    File.Delete(disabledMarker);
                    return plugin.ToDescriptor();
                }
            }
            catch
            {
                File.Delete(disabledMarker);
                throw;
            }

            var descriptor = plugin.Descriptor with { State = "Disabled", DirectoryPath = sourceDirectory };
            var disabledPlugin = CreateDisabledRuntime(descriptor);
            _plugins[pluginName] = disabledPlugin;
            await File.WriteAllTextAsync(disabledMarker, JsonSerializer.Serialize(descriptor), cancellationToken);
            if (magpie) await WriteMagpieProjectionAsync(null, cancellationToken);
            return disabledPlugin.ToDescriptor();
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    public Task ReloadAsync(string? name, CancellationToken cancellationToken = default)
        => ReloadWithResultsAsync(name, cancellationToken);

    internal async Task<IReadOnlyList<PluginReloadResult>> ReloadWithResultsAsync(string? name, CancellationToken cancellationToken)
    {
        var results = new List<PluginReloadResult>();
        void Record(string key, string outcome, string? reason = null)
        {
            var activeVersion = _plugins.TryGetValue(key, out var current) && current.Descriptor.State == "Active"
                ? current.Descriptor.Version : null;
            results.Add(new PluginReloadResult(key, outcome, activeVersion, reason));
        }
        await EnterCatalogAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_pluginRoot);
            EnsureSubscriptionDirectory();
            CleanStaleStagingOnStartup();

            var sourceDirectories = await NormalizeMagpieDirectoriesAsync(
                Directory.EnumerateDirectories(_pluginRoot)
                    .Where(path => !Path.GetFileName(path).StartsWith('.'))
                    .ToArray(), cancellationToken);
            var installedNames = sourceDirectories
                .Select(Path.GetFileName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var magpie = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var sourceDirectory in sourceDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pluginName = Path.GetFileName(sourceDirectory);
                if (name is not null && !pluginName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    if (File.Exists(Path.Combine(DisabledPluginRoot, pluginName + ".disabled")))
                    {
                        await KeepDisabledAsync(pluginName, sourceDirectory, cancellationToken);
                        if (_plugins[pluginName].Descriptor.State == "Disabled") Record(pluginName, "disabled");
                        else Record(pluginName, "failed", DrainFailure);
                        continue;
                    }

                    if (IsMagpie(pluginName, sourceDirectory))
                    {
                        magpie[pluginName] = sourceDirectory;
                        continue;
                    }
                    var reason = await LoadDirectoryAsync(pluginName, sourceDirectory, cancellationToken);
                    Record(pluginName, reason is null ? "loaded" : "failed", reason);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "plugin reload file access failed name={PluginName}", pluginName);
                    Record(pluginName, "failed", "插件文件读写失败，请检查文件及目录权限。");
                }
            }

            foreach (var (pluginName, plugin) in _plugins.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (name is not null && !pluginName.Equals(name, StringComparison.OrdinalIgnoreCase)
                    || installedNames.Contains(pluginName))
                    continue;

                if (plugin.Descriptor is { Runtime: "magpie", State: "Active" })
                {
                    magpie[pluginName] = null;
                    continue;
                }
                if (!await DrainAndUnloadAsync(plugin, cancellationToken))
                {
                    Record(pluginName, "failed", DrainFailure);
                    continue;
                }
                _plugins.TryRemove(pluginName, out _);
                Record(pluginName, "removed");
                logger.LogInformation("plugin removed name={PluginName}", pluginName);
            }
            if (magpie.Count > 0)
            {
                var error = await SwitchMagpieAsync(magpie, cancellationToken);
                foreach (var (id, path) in magpie)
                    Record(id, error is not null ? "failed" : path is null ? "removed" : "loaded", error);
            }
            else if (Directory.Exists(_pluginRoot) && Directory.EnumerateDirectories(_pluginRoot)
                         .Any(path => !Path.GetFileName(path).StartsWith('.') && IsMagpiePackageDirectory(path)))
            {
                await WriteMagpieProjectionAsync(null, cancellationToken);
            }
            return results;
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private async Task KeepDisabledAsync(
        string pluginName,
        string sourceDirectory,
        CancellationToken cancellationToken)
    {
        if (!_plugins.TryGetValue(pluginName, out var plugin))
        {
            var markerPath = Path.Combine(DisabledPluginRoot, pluginName + ".disabled");
            var descriptor = new PluginDescriptor(
                PluginKey: pluginName,
                Name: pluginName,
                Version: "unknown",
                State: "Disabled",
                DirectoryPath: sourceDirectory,
                LoadedAt: DateTimeOffset.UtcNow,
                InFlight: 0);
            try
            {
                if (JsonSerializer.Deserialize<PluginDescriptor>(await File.ReadAllTextAsync(markerPath, cancellationToken)) is { } saved)
                    descriptor = saved with { State = "Disabled", DirectoryPath = sourceDirectory, InFlight = 0 };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(exception, "failed to read disabled plugin metadata name={PluginName}", pluginName);
            }

            _plugins[pluginName] = CreateDisabledRuntime(descriptor);
            return;
        }

        if (plugin.Descriptor.State == "Active"
            && !await DrainAndUnloadAsync(plugin, cancellationToken))
            return;

        var disabledDescriptor = plugin.Descriptor with { State = "Disabled", DirectoryPath = sourceDirectory };
        _plugins[pluginName] = CreateDisabledRuntime(disabledDescriptor);
        var disabledMarker = Path.Combine(DisabledPluginRoot, pluginName + ".disabled");
        await File.WriteAllTextAsync(disabledMarker, JsonSerializer.Serialize(disabledDescriptor), cancellationToken);
    }

    private async Task<string[]> NormalizeMagpieDirectoriesAsync(
        string[] sourceDirectories,
        CancellationToken cancellationToken)
    {
        var inspected = new Dictionary<string, (string Name, PluginReleaseEntry Entry)>(StringComparer.Ordinal);
        var canonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in sourceDirectories)
        {
            if (!IsMagpiePackageDirectory(directory)) continue;
            try
            {
                var entry = PluginReleaseService.InspectMagpie(directory, out _);
                var currentName = Path.GetFileName(directory);
                inspected.Add(directory, (currentName, entry));
                if (entry.Id.Equals(currentName, StringComparison.OrdinalIgnoreCase))
                    canonical[entry.Id] = directory;
            }
            catch (InvalidDataException) { }
        }

        var normalized = new List<string>(sourceDirectories.Length);
        foreach (var directory in sourceDirectories)
        {
            if (!inspected.TryGetValue(directory, out var item))
            {
                normalized.Add(directory);
                continue;
            }
            if (item.Entry.Id.Equals(item.Name, StringComparison.OrdinalIgnoreCase))
            {
                normalized.Add(directory);
                continue;
            }
            if (canonical.TryGetValue(item.Entry.Id, out var existing) && Directory.Exists(existing))
            {
                RemoveLegacyMagpieDuplicate(directory, item.Name, item.Entry.Id);
                continue;
            }
            var migrated = Path.Combine(_pluginRoot, item.Entry.Id);
            if (Directory.Exists(migrated))
            {
                logger.LogWarning("legacy Magpie plugin directory cannot migrate because canonical path exists from={Old} to={New}",
                    item.Name, item.Entry.Id);
                normalized.Add(directory);
                continue;
            }
            normalized.Add(await MigrateMagpieDirectoryAsync(directory, item.Name, item.Entry, migrated, cancellationToken));
            canonical[item.Entry.Id] = migrated;
        }
        return normalized.ToArray();
    }

    private async Task<string> MigrateMagpieDirectoryAsync(
        string directory,
        string currentName,
        PluginReleaseEntry entry,
        string migrated,
        CancellationToken cancellationToken)
    {
        var marker = Path.Combine(DisabledPluginRoot, currentName + ".disabled");
        var canonicalMarker = Path.Combine(DisabledPluginRoot, entry.Id + ".disabled");
        var wasDisabled = File.Exists(marker) || File.Exists(canonicalMarker);
        PluginDescriptor? saved = null;
        foreach (var path in new[] { canonicalMarker, marker })
        {
            if (!File.Exists(path)) continue;
            try { saved ??= JsonSerializer.Deserialize<PluginDescriptor>(await File.ReadAllTextAsync(path, cancellationToken)); }
            catch (JsonException) { }
        }
        if (File.Exists(marker)) File.Delete(marker);
        Directory.Move(directory, migrated);
        if (wasDisabled)
        {
            Directory.CreateDirectory(DisabledPluginRoot);
            var descriptor = (saved ?? new PluginDescriptor(entry.Id, entry.Name, entry.Version, "Disabled", migrated,
                DateTimeOffset.UtcNow, 0) { Runtime = entry.Runtime }) with
            {
                PluginKey = entry.Id,
                DirectoryPath = migrated
            };
            await File.WriteAllTextAsync(canonicalMarker, JsonSerializer.Serialize(descriptor), cancellationToken);
        }
        logger.LogInformation("migrated Magpie plugin directory from={Old} to={New}", currentName, entry.Id);
        return migrated;
    }

    private void RemoveLegacyMagpieDuplicate(string directory, string currentName, string canonicalId)
    {
        var marker = Path.Combine(DisabledPluginRoot, currentName + ".disabled");
        Directory.Delete(directory, recursive: true);
        if (File.Exists(marker)) File.Delete(marker);
        logger.LogInformation("removed duplicate legacy Magpie plugin directory from={Old} canonical={New}",
            currentName, canonicalId);
    }

    private static RuntimePlugin CreateDisabledRuntime(PluginDescriptor descriptor)
        => new(descriptor, [], [], [], null);

    /// <summary>映射启动时发现的插件端点特性。</summary>
    public void MapEndpoints(WebApplication app)
    {
        if (Interlocked.Exchange(ref _endpointsMapped, 1) != 0) return;
        app.MapMethods(
            "/api/plugins/{pluginKey}/{**route}",
            ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD"],
            (Delegate)InvokeEndpointAsync);
    }

    private async Task<IResult> InvokeEndpointAsync(HttpContext context)
    {
        var pluginKey = context.Request.RouteValues["pluginKey"]?.ToString();
        var requestedRoute = context.Request.RouteValues["route"]?.ToString();
        if (string.IsNullOrWhiteSpace(pluginKey)
            || !TryNormalizeRoute(requestedRoute, out var route)
            || !_plugins.TryGetValue(pluginKey, out var plugin))
            return Results.NotFound();

        var endpoint = plugin.Endpoints.FirstOrDefault(item =>
            item.Auth != PluginAuthPolicy.Internal
            && item.Route.Equals(route, StringComparison.OrdinalIgnoreCase)
            && item.Method.Equals(context.Request.Method, StringComparison.OrdinalIgnoreCase));
        if (endpoint is null) return Results.NotFound();

        // 只有显式 Anonymous 才公开；其他策略仍沿用原管理认证，不把旧 ApiKey/Custom 路由意外放开。
        var anonymous = endpoint.Auth == PluginAuthPolicy.Anonymous;
        if (!anonymous && !Authorize(PluginAuthPolicy.AdminSession, context))
            return Results.Json(new { error = "admin authentication required" }, statusCode: 401);
        if (IsUnsafeMethod(context.Request.Method)
            && !(anonymous ? HasValidAnonymousRequest(context) : HasValidCsrf(context)))
            return Results.Json(new { error = "csrf validation failed" }, statusCode: 403);
        if (anonymous)
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers.XContentTypeOptions = "nosniff";
        }
        if (context.Request.ContentLength > MaxPluginRequestBodyBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        if (!plugin.TryEnterEndpoint()) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await TryWritePluginLogAsync(new PluginLog
            {
                PluginKey = pluginKey,
                EventType = "endpoint.started",
                Message = "插件管理端点开始执行",
                Level = "Debug",
                DetailsJson = JsonSerializer.Serialize(new { method = context.Request.Method, route })
            });

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(_execution.EndpointTimeout);
            try
            {
                var result = await endpoint.InvokeAsync(new PluginHttpContext
                {
                    PluginKey = endpoint.PluginKey,
                    Platform = endpoint.Platform,
                    CancellationToken = timeout.Token,
                    Query = context.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                    Body = await ReadBodyAsync(context, timeout.Token)
                });
                await TryWritePluginLogAsync(new PluginLog
                {
                    PluginKey = pluginKey,
                    EventType = "endpoint.completed",
                    Message = "插件管理端点执行完成",
                    Level = "Debug",
                    StatusCode = result.StatusCode,
                    DurationMs = (int)stopwatch.ElapsedMilliseconds,
                    DetailsJson = JsonSerializer.Serialize(new { method = context.Request.Method, route })
                });
                if (result.StatusCode != 204
                    && string.Equals(result.ContentType?.Split(';', 2)[0].Trim(), "text/html", StringComparison.OrdinalIgnoreCase))
                {
                    if (result.Body is not string html)
                        return Results.Json(new { error = "HTML plugin responses require a string body" }, statusCode: 500);
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Headers["Referrer-Policy"] = "no-referrer";
                    context.Response.Headers.XContentTypeOptions = "nosniff";
                    context.Response.Headers.ContentSecurityPolicy =
                        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
                    return Results.Content(html, "text/html; charset=utf-8", System.Text.Encoding.UTF8, result.StatusCode);
                }
                return result.StatusCode == 204
                    ? Results.NoContent()
                    : Results.Json(result.Body, statusCode: result.StatusCode, contentType: result.ContentType);
            }
            catch (PluginRequestBodyTooLargeException)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                await TryWritePluginLogAsync(new PluginLog
                {
                    PluginKey = pluginKey,
                    EventType = "endpoint.timeout",
                    Message = "插件管理端点超时",
                    Level = "Error",
                    StatusCode = StatusCodes.Status504GatewayTimeout,
                    DurationMs = (int)stopwatch.ElapsedMilliseconds,
                    DetailsJson = JsonSerializer.Serialize(new { method = context.Request.Method, route })
                });
                return Results.Json(new { error = "plugin endpoint timed out" }, statusCode: 504);
            }
        }
        finally
        {
            plugin.ExitEndpoint();
        }
    }

    private void CleanStaleStagingOnStartup()
    {
        if (Interlocked.Exchange(ref _stagingInitialized, 1) != 0) return;

        var stagingRoot = Path.Combine(_pluginRoot, ".staging");
        try
        {
            if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "failed to clean stale plugin staging path={Path}", stagingRoot);
        }
    }

    private bool Authorize(PluginAuthPolicy policy, HttpContext context)
    {
        if (policy == PluginAuthPolicy.Anonymous) return true;

        var principal = context.Request.Cookies["router_admin_session"] is { } session
            ? adminAuth.Validate(session)
            : null;
        var isAdmin = principal?.Roles.Contains("admin", StringComparer.OrdinalIgnoreCase) == true;
        if (isAdmin) context.Items[typeof(AdminPrincipal)] = principal!;

        var supplied = context.Request.Headers.Authorization.ToString();
        var bearer = supplied.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? supplied["Bearer ".Length..].Trim()
            : string.Empty;
        var hasApiKey = !string.IsNullOrWhiteSpace(apiKeys.Current)
            && CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(apiKeys.Current),
                System.Text.Encoding.UTF8.GetBytes(bearer));

        return policy switch
        {
            PluginAuthPolicy.AdminSession => isAdmin,
            PluginAuthPolicy.ApiKey => hasApiKey,
            PluginAuthPolicy.AdminSessionOrApiKey => isAdmin || hasApiKey,
            _ => false
        };
    }

    private async Task TryWritePluginLogAsync(PluginLog log)
    {
        try
        {
            await pluginLogs.WriteAsync(log, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "plugin endpoint detail log persistence failed pluginKey={PluginKey} event={EventType}",
                log.PluginKey,
                log.EventType);
        }
    }

    private async Task EnterCatalogAsync(CancellationToken token)
    {
        await _reloadLock.WaitAsync(token);
        if (!_disposed) return;
        _reloadLock.Release();
        throw new ObjectDisposedException(nameof(PluginCatalog));
    }

    public async ValueTask DisposeAsync()
    {
        await _reloadLock.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            await StopMagpieAsync();
            foreach (var plugin in _plugins.Values)
                await DrainAndUnloadAsync(plugin, CancellationToken.None);
        }
        finally { _reloadLock.Release(); }
    }

    private const string DrainFailure = "旧版任务或请求未能在限时内结束，请稍后重试。";

    private async Task<string?> LoadDirectoryAsync(string pluginName, string sourceDirectory, CancellationToken cancellationToken)
    {
        if (IsMagpie(pluginName, sourceDirectory))
            return await SwitchMagpieAsync(new() { [pluginName] = sourceDirectory }, cancellationToken);
        if (_plugins.TryGetValue(pluginName, out var current) && current.Descriptor.Runtime == "magpie")
            return "请先移除已有的 Magpie 插件再更换运行时。";
        var loader = _loaders.FirstOrDefault(item => item.CanLoad(sourceDirectory, pluginName));
        if (loader is null)
        {
            logger.LogWarning("plugin directory has no supported package name={PluginName} path={Path}", pluginName, sourceDirectory);
            return "未找到受支持的插件入口，请检查包结构。";
        }
        var stagingDirectory = Path.Combine(_pluginRoot, ".staging", pluginName,
            DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
        LoadedPlugin? candidate = null;
        var failure = "插件包加载或校验失败，请检查清单、入口与宿主兼容性。";
        try
        {
            Directory.CreateDirectory(stagingDirectory);
            candidate = await loader.LoadAsync(pluginName, sourceDirectory, stagingDirectory, cancellationToken);
            failure = "插件声明的平台与其他已加载插件冲突。";
            foreach (var platform in candidate.Platforms)
                if (platforms.Get(platform.Name) is { } owner
                    && !owner.PluginKey.Equals(candidate.PluginKey, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The requested platform belongs to another plugin.");

            var tracked = candidate.Platforms.Select(item => new TrackedTerminal(item.Terminal, item.Tasks)).ToArray();
            var registrations = candidate.Platforms.Select((item, index) => new PlatformRegistration(
                item.Name, item.PluginKey, item.DisplayName, tracked[index], item.ProbeEndpoint)
            { ModelCacheTtl = item.ModelCacheTtl }).ToArray();
            var runtime = new RuntimePlugin(candidate.Describe(pluginName, stagingDirectory), registrations, tracked,
                candidate.Endpoints, candidate.MainPage, candidate);
            failure = "插件启动失败，请检查宿主日志。";
            await candidate.StartAsync(cancellationToken);

            failure = "插件切换失败，请检查宿主日志。";
            if (_plugins.TryGetValue(pluginName, out var previous)
                && !await DrainAndUnloadAsync(previous, cancellationToken)) return DrainFailure;
            foreach (var item in candidate.Platforms)
                policyRegistry.Set(item.PluginKey, item.Name, item.Configuration.BuiltProxyPolicy, item.Configuration.BuiltAccountPolicy);
            foreach (var registration in registrations)
            {
                platforms.Register(registration);
                modelCatalog.Invalidate(registration.Name);
            }
            _plugins[pluginName] = runtime;
            candidate = null; // 只有校验、启动和旧版本排空均成功后，才移交资源所有权。
            logger.LogInformation("plugin activated name={PluginName} version={Version} path={Path}", pluginName, runtime.Descriptor.Version, stagingDirectory);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger.LogError(exception, "plugin activation failed name={PluginName}", pluginName);
            if (!_plugins.ContainsKey(pluginName))
                _plugins[pluginName] = CreateDisabledRuntime(new PluginDescriptor(pluginName, pluginName, "unknown", "Failed",
                    sourceDirectory, DateTimeOffset.UtcNow, 0)
                { Runtime = loader.Runtime });
            return failure;
        }
        finally
        {
            if (candidate is not null) await DisposePackageAsync(candidate);
            if (!_plugins.TryGetValue(pluginName, out var active) || active.Descriptor.DirectoryPath != stagingDirectory)
                TryDeleteSnapshot(stagingDirectory);
        }
    }

    private void EnsureSubscriptionDirectory()
    {
        var legacy = Path.Combine(_pluginRoot, "subscription");
        var legacyStorage = Directory.Exists(legacy)
            && !File.Exists(Path.Combine(legacy, "plugin.json"))
            && !Directory.EnumerateFiles(legacy, "*.dll", SearchOption.TopDirectoryOnly).Any();
        if (legacyStorage && !Directory.Exists(SubscriptionRoot))
            Directory.Move(legacy, SubscriptionRoot);
        else Directory.CreateDirectory(SubscriptionRoot);

        if (!legacyStorage || !Directory.Exists(legacy)) return;
        var legacyState = Path.Combine(legacy, "subscriptions.json");
        if (File.Exists(legacyState))
        {
            var state = Path.Combine(SubscriptionRoot, "subscriptions.json");
            if (File.Exists(state))
                throw new InvalidOperationException("Both legacy and current plugin subscription files exist; keep both and resolve the conflict before starting the host.");
            File.Move(legacyState, state);
        }
        var legacyDownloads = Path.Combine(legacy, ".downloads");
        var downloads = Path.Combine(SubscriptionRoot, ".downloads");
        if (Directory.Exists(legacyDownloads) && !Directory.Exists(downloads))
            Directory.Move(legacyDownloads, downloads);
        if (!Directory.EnumerateFileSystemEntries(legacy).Any()) Directory.Delete(legacy);
    }

    private async ValueTask DisposePackageAsync(LoadedPlugin package)
    {
        try { await package.DisposeAsync(); }
        catch (Exception exception) { logger.LogWarning(exception, "plugin cleanup failed name={PluginName}", package.PluginKey); }
    }

    private void TryDeleteSnapshot(string path)
    {
        var boundary = Path.GetFullPath(Path.Combine(_pluginRoot, ".staging")) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(path);
        if (!target.StartsWith(boundary, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return;
        try { if (Directory.Exists(target)) Directory.Delete(target, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 可回收的 CLR 程序集可能到 GC 时才解除映射，启动时会清理这些快照。
            logger.LogDebug(exception, "plugin snapshot is still in use path={Path}", target);
        }
    }
    private static async Task<object?> ReadBodyAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (context.Request.ContentLength is 0)
            return null;
        if (context.Request.ContentLength > MaxPluginRequestBodyBytes)
            throw new PluginRequestBodyTooLargeException();

        await using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var count = await context.Request.Body.ReadAsync(chunk, cancellationToken);
            if (count == 0) break;
            if (buffer.Length + count > MaxPluginRequestBodyBytes)
                throw new PluginRequestBodyTooLargeException();
            await buffer.WriteAsync(chunk.AsMemory(0, count), cancellationToken);
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.ToArray());
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryNormalizeRoute(string? value, out string route)
    {
        try
        {
            route = PluginEndpointDefinition.NormalizeRoute(value ?? string.Empty);
            return true;
        }
        catch (InvalidOperationException)
        {
            route = string.Empty;
            return false;
        }
    }

    private static bool IsUnsafeMethod(string method)
        => HttpMethods.IsPost(method)
            || HttpMethods.IsPut(method)
            || HttpMethods.IsPatch(method)
            || HttpMethods.IsDelete(method);

    private static bool HasValidCsrf(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        var expected = $"{context.Request.Scheme}://{context.Request.Host}";
        if (!string.IsNullOrWhiteSpace(origin)
            && !string.Equals(origin.TrimEnd('/'), expected.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            return false;

        var cookie = context.Request.Cookies["router_admin_csrf"];
        var header = context.Request.Headers["X-CSRF-Token"].ToString();
        return !string.IsNullOrWhiteSpace(cookie)
            && !string.IsNullOrWhiteSpace(header)
            && CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(cookie),
                System.Text.Encoding.UTF8.GetBytes(header));
    }

    private static bool HasValidAnonymousRequest(HttpContext context)
    {
        // 匿名 JSON API 不借用管理员 Cookie/CSRF；阻止跨站表单和浏览器跨源调用。
        if (!context.Request.HasJsonContentType()) return false;
        var site = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site is not ("same-origin" or "none")) return false;
        var origin = context.Request.Headers.Origin.ToString();
        return string.IsNullOrEmpty(origin)
            || string.Equals(origin.TrimEnd('/'), $"{context.Request.Scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> DrainAndUnloadAsync(RuntimePlugin plugin, CancellationToken cancellationToken)
    {
        if (plugin.Descriptor is { Runtime: "magpie", State: "Active" })
            return await SwitchMagpieAsync(new() { [plugin.Descriptor.PluginKey] = null }, cancellationToken) is null;
        plugin.Descriptor = plugin.Descriptor with { State = "Draining" };
        foreach (var terminal in plugin.Terminals)
            terminal.BeginDrain();

        try
        {
            if (plugin.Package is not null)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_execution.DrainTimeout);
                await plugin.Package.DrainJobsAsync(timeout.Token);
            }
            await plugin.WaitForEndpointsAsync(_execution.DrainTimeout, cancellationToken);
            foreach (var terminal in plugin.Terminals)
                await terminal.WaitForDrainAsync(_execution.DrainTimeout, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            plugin.ResumeEndpoints();
            plugin.Package?.ResumeJobs();
            foreach (var terminal in plugin.Terminals)
                terminal.ResumeAfterDrainFailure();
            logger.LogWarning("plugin drain timed out name={PluginName}", plugin.Descriptor.Name);
            plugin.Descriptor = plugin.Descriptor with { State = "Active" };
            return false;
        }

        if (plugin.Package is not null) await DisposePackageAsync(plugin.Package);
        foreach (var registration in plugin.Platforms)
        {
            platforms.Remove(registration.Name);
            modelCatalog.Invalidate(registration.Name);
        }
        policyRegistry.Remove(plugin.Descriptor.PluginKey);
        TryDeleteSnapshot(plugin.Descriptor.DirectoryPath);
        plugin.Descriptor = plugin.Descriptor with { State = "Unloaded" };
        logger.LogInformation("plugin unloaded name={PluginName}", plugin.Descriptor.Name);
        return true;
    }

    private sealed class RuntimePlugin(
        PluginDescriptor descriptor,
        IReadOnlyList<PlatformRegistration> platforms,
        IReadOnlyList<TrackedTerminal> terminals,
        IReadOnlyList<PluginEndpointDefinition> endpoints,
        PluginMainPage? mainPage,
        LoadedPlugin? package = null)
    {
        private readonly object _endpointGate = new();
        private int _endpointInFlight;
        private bool _endpointsDraining;

        public PluginDescriptor Descriptor { get; set; } = descriptor;
        public IReadOnlyList<PlatformRegistration> Platforms { get; } = platforms;
        public IReadOnlyList<TrackedTerminal> Terminals { get; } = terminals;
        public IReadOnlyList<PluginEndpointDefinition> Endpoints { get; } = endpoints;
        public PluginMainPage? MainPage => Descriptor.State == "Active" ? mainPage : null;
        public LoadedPlugin? Package { get; } = package;

        public bool TryEnterEndpoint()
        {
            lock (_endpointGate)
            {
                if (_endpointsDraining) return false;
                _endpointInFlight++;
                return true;
            }
        }

        public void ExitEndpoint()
        {
            lock (_endpointGate) _endpointInFlight--;
        }

        public async Task WaitForEndpointsAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            lock (_endpointGate) _endpointsDraining = true;
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                while (true)
                {
                    lock (_endpointGate)
                    {
                        if (_endpointInFlight == 0) return;
                    }
                    await Task.Delay(25, timeoutSource.Token);
                }
            }
            catch
            {
                lock (_endpointGate) _endpointsDraining = false;
                throw;
            }
        }

        public void ResumeEndpoints()
        {
            lock (_endpointGate) _endpointsDraining = false;
        }

        public PluginDescriptor ToDescriptor()
        {
            lock (_endpointGate)
            {
                var page = MainPage;
                var magpiePage = Package?.MagpiePage;
                // 仅纯提供方插件由管理后台提供原生账号页；带页面或看板入口的包使用自己的入口。
                var subscription = Descriptor is { Runtime: "magpie", State: "Active" } && page is null &&
                    magpiePage is null && Platforms.Count > 0;
                return Descriptor with
                {
                    InFlight = Terminals.Sum(terminal => terminal.InFlight) + _endpointInFlight + (Package?.JobInFlight ?? 0),
                    // 停用标记可能保留旧页面元数据，菜单应以当前可用页面为准。
                    HasMainPage = page is not null || magpiePage is not null || subscription,
                    MainPageTitle = page?.Title ?? magpiePage?.ExternalTitle ?? (subscription ? Descriptor.Name : null),
                    MainPageVersion = subscription || magpiePage is not null ? Descriptor.Version : page?.Version,
                    HasDashboard = magpiePage?.HasDashboard ?? Descriptor.HasDashboard,
                    HasRealPage = magpiePage?.HasRealPage ?? Descriptor.HasRealPage,
                    RequiresBackend = magpiePage?.RequiresBackend ?? Descriptor.RequiresBackend,
                    PageOnly = magpiePage?.PageOnly ?? Descriptor.PageOnly
                };
            }
        }
    }

    private sealed class TrackedTerminal(
        IPlatformTerminal inner,
        IReadOnlyList<ScheduledTaskRegistration> scheduledTasks)
        : IPlatformTerminal, IPluginScheduledTaskProvider, Magpie.IModelScopeTerminal, IPluginModelCooldownTerminal
    {
        private int _inFlight;
        private int _draining;
        private readonly object _gate = new();
        private readonly IPlatformTerminal _inner = inner;
        private readonly IReadOnlyList<ScheduledTaskRegistration> _scheduledTasks = scheduledTasks;

        public IReadOnlyList<string> CredentialKinds { get; } = GetDeclaredCredentialKinds(inner);
        public bool IsMagpie => _inner is Magpie.MagpiePlatformTerminal;
        bool IPluginModelCooldownTerminal.SupportsModelCooldown
            => _inner is IPluginModelCooldownTerminal { SupportsModelCooldown: true };

        public int InFlight => Volatile.Read(ref _inFlight);

        public async Task<PluginInvocationResult> InvokeAsync(PluginAttemptContext context)
        {
            if (!TryEnterInvocation())
                throw new InvalidOperationException("plugin terminal is draining");

            var transferred = false;
            AdapterResponse? pending = null;
            try
            {
                var result = await _inner.InvokeAsync(context);
                pending = result.Response;
                if (!PluginResponseLifetime.HasStream(result.Response)) return result;
                var response = PluginResponseLifetime.Ensure(result.Response);
                ((PluginResponseLifetime)response.Lifetime!).OnCompleted(_ =>
                {
                    Interlocked.Decrement(ref _inFlight);
                    return ValueTask.CompletedTask;
                });
                transferred = true;
                return result with { Response = response };
            }
            catch
            {
                if (pending?.Lifetime is { } lifetime) await lifetime.DisposeAsync();
                throw;
            }
            finally { if (!transferred) Interlocked.Decrement(ref _inFlight); }
        }

        public async Task<IReadOnlyList<ModelDescriptor>> GetModelsAsync(ModelQueryContext context, CancellationToken cancellationToken)
        {
            if (!TryEnterInvocation()) return [];
            try { return await _inner.GetModelsAsync(context, cancellationToken); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        public Task<bool> AllowsModelAsync(string model, CancellationToken cancellationToken)
            => _inner is Magpie.IModelScopeTerminal scope
                ? scope.AllowsModelAsync(model, cancellationToken)
                : Task.FromResult(true);

        public async Task<CredentialValidationResult> ValidateCredentialAsync(Credential credential, CancellationToken cancellationToken)
        {
            if (!TryEnterInvocation()) return new CredentialValidationResult(false, "plugin is draining");
            try { return await _inner.ValidateCredentialAsync(credential, cancellationToken); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        public IReadOnlyList<ScheduledTaskRegistration> ScheduledTasks
        {
            get
            {
                if (Volatile.Read(ref _draining) != 0) return [];

                return _scheduledTasks
                    .Select(task => task with
                    {
                        ExecuteAsync = context => InvokeScheduledTaskAsync(task, context)
                    })
                    .ToArray();
            }
        }

        public void BeginDrain()
        {
            lock (_gate) Volatile.Write(ref _draining, 1);
        }

        private async Task InvokeScheduledTaskAsync(
            ScheduledTaskRegistration task,
            PluginScheduledTaskContext context)
        {
            if (!TryEnterInvocation()) return;

            try { await task.ExecuteAsync(context); }
            finally { Interlocked.Decrement(ref _inFlight); }
        }

        private bool TryEnterInvocation()
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _draining) != 0) return false;
                Interlocked.Increment(ref _inFlight);
                return true;
            }
        }

        public async Task WaitForDrainAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            BeginDrain();
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                while (Volatile.Read(ref _inFlight) > 0)
                    await Task.Delay(25, timeoutSource.Token);
            }
            catch
            {
                lock (_gate) Volatile.Write(ref _draining, 0);
                throw;
            }
        }

        public void ResumeAfterDrainFailure()
        {
            lock (_gate) Volatile.Write(ref _draining, 0);
        }
    }

    private sealed class PluginRequestBodyTooLargeException : Exception { }
}
