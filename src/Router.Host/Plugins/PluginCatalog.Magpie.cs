using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Router.Contracts.Plugins;
using Router.Contracts.Host;
using Router.Host.Plugins.Magpie;

namespace Router.Host.Plugins;

public sealed partial class PluginCatalog
{
    private MagpieHost? _magpie;
    private Task _retiring = Task.CompletedTask;
    private readonly CancellationTokenSource _stopMagpie = new();

    internal MagpieHost? ActiveMagpieHost => _magpie;

    private static bool IsMagpie(string name, string root) =>
        name.StartsWith("magpie-", StringComparison.Ordinal) && File.Exists(Path.Combine(root, "package.json")) &&
        !File.Exists(Path.Combine(root, "plugin.json")) && !Directory.EnumerateFiles(root, "*.dll").Any() &&
        !IsStaticPagePackage(root);

    private static bool IsStaticPagePackage(string root)
    {
        try
        {
            var package = PluginReleaseService.ReadMagpieManifest(root);
            return MagpieManifest.HasPage(package) && !MagpieManifest.NeedsBackend(root, package);
        }
        catch (InvalidDataException) { return false; }
    }

    // 由 _reloadLock 串行调用。整批只启动一次 Bun，候选集合校验完成前不修改现有注册。
    private async Task<string?> SwitchMagpieAsync(Dictionary<string, string?> changes, CancellationToken token)
    {
        var previous = _magpie;
        var old = previous is null
            ? []
            : previous.LoadedPackages.Keys
                .Select(key => _plugins.TryGetValue(key, out var plugin) ? plugin : null)
                .OfType<RuntimePlugin>()
                .ToArray();
        var oldKeys = previous?.LoadedPackages.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var sources = previous is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : previous.LoadedPackages.Values.ToDictionary(item => item.Key, item => item.Target, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, path) in changes)
        {
            if (path is null) sources.Remove(key);
            else if (_plugins.TryGetValue(key, out var existing) && existing.Descriptor.Runtime != "magpie")
                return "插件 ID 与其他运行时冲突。";
            else sources[key] = path;
        }

        var root = Path.Combine(_pluginRoot, ".staging", "magpie-" + Guid.NewGuid().ToString("N"));
        MagpieHost? candidate = null;
        var next = new List<RuntimePlugin>();
        var activeKeys = sources.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            await _retiring.WaitAsync(_execution.DrainTimeout, token);
            if (sources.Count == 0)
            {
                token.ThrowIfCancellationRequested();
                await WriteMagpieProjectionAsync(activeKeys, token);
            }
            else
            {
                var packages = new List<MagpiePackage>();
                var entries = new Dictionary<string, PluginReleaseEntry>(StringComparer.OrdinalIgnoreCase);
                var stored = ReadStoredPluginOptions();
                var pageServices = new List<(MagpiePackage Package, MagpiePageServiceSpec Service)>();
                foreach (var (key, source) in sources)
                {
                    token.ThrowIfCancellationRequested();
                    if (!SafePluginKey(key)) throw new InvalidDataException("非法 Magpie 插件 ID。");
                    var target = Path.Combine(root, key);
                    await CopyMagpieAsync(source, target, token);
                    var entry = PluginReleaseService.InspectMagpie(target, out var manifest);
                    if (entry.Id != key) throw new InvalidDataException("Magpie 包名与目录不匹配。");
                    var defaults = manifest["magpie"]?["options"] as JsonObject;
                    var options = MergeOptions(defaults, stored[key] as JsonObject);
                    packages.Add(new MagpiePackage(key, manifest["name"]!.GetValue<string>(), target, options,
                        MagpieManifest.GatewayPath(target, manifest)));
                    entries.Add(key, entry);
                    if (MagpieManifest.NeedsBackend(target, manifest) && MagpieManifest.PageService(manifest) is { } service)
                        pageServices.Add((packages[^1], service));
                }
                AssignPageServicePorts(pageServices);
                // 投影必须先于 Bun 启动：后台守护进程会读取 .magpie/plugins.json 中的启停与选项。
                await WriteMagpieProjectionAsync(activeKeys, token);
                var bun = await MagpieBun.EnsureAsync(configuration, token);
                candidate = new MagpieHost(Path.Combine(_pluginRoot, ".magpie"), packages, bun, logger, _magpieAddress,
                    async ct => await WriteMagpieProjectionAsync(activeKeys, ct));
                var client = await candidate.ClientAsync(token);
                foreach (var package in packages)
                {
                    var path = package.Target;
                    var entry = entries[package.Key];
                    var manifest = PluginReleaseService.ReadMagpieManifest(path);
                    MagpiePage? page = null;
                    if (MagpieManifest.HasPage(manifest))
                        page = await MagpieManifest.ReadPageAsync(path, manifest, entry.Name, token, package.Options);
                    else if (MagpieManifest.IsDashboard(manifest))
                        page = new MagpiePage("", [], [], manifest["magpie"]?["options"] as JsonObject ?? new JsonObject(),
                            PageOnly: true, HasDashboard: true, HasRealPage: false, RequiresBackend: true,
                            ExternalTitle: entry.Name, DefaultPort: MagpieManifest.DefaultPort(manifest));

                    var names = candidate.Platforms[package.Key];
                    LoadedPlatform[] loaded = [];
                    if (names.Length > 0)
                    {
                        foreach (var name in names)
                            if (platforms.Get(name) is { } owner && owner.PluginKey != package.Key)
                                throw new InvalidDataException($"平台 {name} 已由其他插件注册。");
                        var host = hostFactory.Create(package.Key, names);
                        var builder = new PluginBuilder();
                        loaded = names.Select(name => new LoadedPlatform(name, package.Key, candidate.DisplayNames[name], null,
                            new MagpiePlatformTerminal(candidate, package.Key, name, _execution.ReadIdleTimeout, _modelCooldowns,
                                MagpieModelFilters), host, builder,
                            [], TimeSpan.FromMinutes(5))).ToArray();
                    }
                    var mainPage = page is { HasRealPage: true }
                        ? new PluginMainPage(page.ExternalTitle ?? entry.Name, page.Html, entry.Version)
                        : null;
                    var loadedPlugin = new LoadedPlugin(package.Key, entry.Version, "magpie", loaded, [], mainPage)
                    {
                        Description = entry.Description,
                        MagpiePage = page
                    };
                    var tracked = loaded.Select(item => new TrackedTerminal(item.Terminal, [])).ToArray();
                    var registrations = loaded.Select((item, index) => new PlatformRegistration(item.Name, package.Key, item.DisplayName, tracked[index])
                        { Enabled = platforms.Get(item.Name)?.Enabled ?? true }).ToArray();
                    var title = loaded.Length > 0
                        ? string.Join(" / ", loaded.Select(item => item.DisplayName).Distinct(StringComparer.OrdinalIgnoreCase))
                        : entry.Name;
                    next.Add(new RuntimePlugin(loadedPlugin.Describe(title, path), registrations, tracked, [], mainPage, loadedPlugin));
                    loadedPlugin.Validate();
                    await loadedPlugin.StartAsync(token);
                }
                // 新登录已被 _reloadLock 阻止，等上一代完成写入后再读取账号快照。
                if (previous is not null)
                {
                    if (!await previous.SignIn.WaitAsync(_execution.DrainTimeout, token)) throw new TimeoutException();
                    previous.SignIn.Release();
                }
                await candidate.Accounts.BindAsync(next.SelectMany(plugin => plugin.Package!.Platforms), client, token);
            }
            token.ThrowIfCancellationRequested();
        }
        catch (Exception e)
        {
            foreach (var plugin in next) await DisposePackageAsync(plugin.Package!);
            if (candidate is not null) await candidate.DisposeAsync();
            TryDeleteSnapshot(root);
            if (token.IsCancellationRequested) throw;
            if (previous is not null) await WriteMagpieProjectionAsync(oldKeys, CancellationToken.None);
            logger.LogWarning("Magpie initialization failed: {ErrorType}", e.GetType().Name);
            foreach (var (key, source) in changes)
                if (source is not null && SafePluginKey(key))
                    _plugins.TryAdd(key, CreateDisabledRuntime(new PluginDescriptor(key, key, "unknown", "Failed", source,
                        DateTimeOffset.UtcNow, 0) { Runtime = "magpie" }));
            return e switch
            {
                TimeoutException => DrainFailure,
                InvalidDataException => e.Message,
                InvalidOperationException { InnerException: System.ComponentModel.Win32Exception } => e.Message,
                _ => "Magpie 初始化失败，请检查 Bun 及插件入口。"
            };
        }

        var retained = next.Select(plugin => plugin.Descriptor.PluginKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in old)
        {
            foreach (var registration in plugin.Platforms)
            {
                platforms.Remove(registration.Name);
                modelCatalog.Invalidate(registration.Name);
            }
            policyRegistry.Remove(plugin.Descriptor.PluginKey);
            if (!retained.Contains(plugin.Descriptor.PluginKey))
                _plugins.TryRemove(plugin.Descriptor.PluginKey, out _);
        }
        _magpie = candidate;
        foreach (var plugin in next)
        {
            foreach (var item in plugin.Package!.Platforms)
                policyRegistry.Set(item.PluginKey, item.Name, item.Configuration.BuiltProxyPolicy, item.Configuration.BuiltAccountPolicy);
            foreach (var registration in plugin.Platforms)
            {
                platforms.Register(registration);
                modelCatalog.Invalidate(registration.Name);
            }
            _plugins[plugin.Descriptor.PluginKey] = plugin;
        }
        if (previous is not null) _retiring = RetireMagpieAsync(previous, old);
        return null;
    }

    internal async Task SyncMagpieAccountAsync(Router.Contracts.Domain.Account account, CancellationToken token)
    {
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is null) return;
            if (_magpie.Platforms.TryGetValue(account.PluginKey, out var names) && names.Contains(account.Platform))
            {
                modelCatalog.Invalidate(account.Platform);
                await _magpie.SyncAccountAsync(account.Platform, account.Id, token);
            }
            await WriteMagpieProjectionAsync(null, token);
        }
        finally { _reloadLock.Release(); }
    }

    internal async Task WarmMagpiePageAsync(string pluginKey, CancellationToken token)
    {
        var host = _magpie;
        if (host is null || !host.LoadedPackages.ContainsKey(pluginKey)) return;
        var startup = StartMagpiePageServiceAsync(host, pluginKey);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        try { await startup.WaitAsync(timeout.Token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Magpie page service warm-up timed out plugin={PluginKey}", pluginKey);
        }
    }

    private async Task StartMagpiePageServiceAsync(MagpieHost host, string pluginKey)
    {
        try { await host.ClientAsync(_stopMagpie.Token); }
        catch (OperationCanceledException) when (_stopMagpie.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception exception)
        {
            logger.LogWarning("Magpie page service warm-up failed plugin={PluginKey} error={ErrorType}: {Error}",
                pluginKey, exception.GetType().Name, exception.Message);
        }
    }

    internal void AssignPageServicePorts(List<(MagpiePackage Package, MagpiePageServiceSpec Service)> services)
    {
        if (services.Count == 0) return;
        var items = services
            .Select(item => (item.Package, item.Service,
                Port: MagpieManifest.ConfiguredPort(item.Service, item.Package.Options)))
            .ToArray();
        var reserved = items.Select(item => item.Port).ToHashSet();
        var assigned = new HashSet<int>();
        foreach (var item in items)
        {
            if (IsPortAvailable(item.Port) && assigned.Add(item.Port)) continue;
            if (item.Service.Option is not { } option)
            {
                assigned.Add(item.Port);
                continue;
            }
            var port = FindFreePort(reserved, assigned);
            item.Package.Options[option] = port;
            assigned.Add(port);
            reserved.Add(port);
            logger.LogWarning(
                "Magpie page service port {DesiredPort} is unavailable for plugin={PluginKey}; using {Port}",
                item.Port, item.Package.Key, port);
        }
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (Exception exception) when (exception is SocketException or UnauthorizedAccessException) { return false; }
    }

    private static int FindFreePort(HashSet<int> reserved, HashSet<int> assigned)
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            int port;
            using (var listener = new TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            if (!reserved.Contains(port) && !assigned.Contains(port)) return port;
        }
        throw new InvalidOperationException("无法为 Magpie 页面服务分配可用端口。");
    }

    private async Task RetireMagpieAsync(MagpieHost host, RuntimePlugin[] old)
    {
        foreach (var plugin in old)
            foreach (var terminal in plugin.Terminals) terminal.BeginDrain();
        while (old.Any(plugin => plugin.ToDescriptor().InFlight != 0) && !_stopMagpie.IsCancellationRequested)
            await Task.Delay(50);
        await host.DisposeAsync();
        foreach (var plugin in old) await DisposePackageAsync(plugin.Package!);
        foreach (var directory in old.Select(plugin => plugin.Descriptor.DirectoryPath).Distinct(StringComparer.OrdinalIgnoreCase))
            TryDeleteSnapshot(Path.GetDirectoryName(directory)!);
    }

    private async Task StopMagpieAsync()
    {
        try
        {
            _stopMagpie.CancelAfter(_execution.DrainTimeout);
            await _retiring;
            if (_magpie is null) return;
            var keys = _magpie.LoadedPackages.Keys.ToDictionary(key => key, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
            await SwitchMagpieAsync(keys, CancellationToken.None);
            await _retiring;
        }
        finally
        {
            _stopMagpie.Dispose();
            // 前一代排空失败时，当前进程仍由目录持有。
            if (_magpie is not null) await _magpie.DisposeAsync();
        }
    }

    internal static async Task CopyMagpieAsync(string source, string target, CancellationToken token)
    {
        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("插件目录不能是链接。");
        Directory.CreateDirectory(target);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("插件包含链接。");
            var destination = Path.Combine(target, Path.GetFileName(path));
            if (attributes.HasFlag(FileAttributes.Directory)) await CopyMagpieAsync(path, destination, token);
            else
            {
                var unixMode = OperatingSystem.IsWindows() ? 0 : File.GetUnixFileMode(path);
                await using (var input = File.OpenRead(path))
                await using (var output = File.Create(destination))
                    await input.CopyToAsync(output, token);
                if (unixMode != 0) PluginReleaseService.ApplyUnixFileMode(destination, unixMode);
            }
        }
    }
}
