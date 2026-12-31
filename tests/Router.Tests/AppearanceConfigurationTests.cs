using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Router.Contracts.Host;
using Router.Host.Configuration;
using Router.Host.Plugins.Magpie;
using Router.Host.Security;
using Router.Infrastructure.Persistence;

namespace Router.Tests;

[TestClass]
public sealed class AppearanceConfigurationTests
{
    [TestMethod]
    public async Task MagpieDashboardEditsReloadImmediatelyAndProtectOtherSettings()
    {
        const string key = "magpie-page-example";
        var path = TestPath();
        File.WriteAllText(path, """{"plugins":{"magpie":{"Dashboards":{"magpie-page-other":"http://other/"}}}}""");
        using var services = CreateServices(path);
        var config = services.GetRequiredService<ConfigFileService>();
        var current = services.GetRequiredService<IConfiguration>();
        var update = new ConfigUpdateRequest { Dashboard = new(key, "http://panel:8081/", "") };
        await config.SaveAsync(update);
        var address = DashboardSettings.Destination(current, key);
        address.Should().Be("http://panel:8081/");
        DashboardSettings.Monitoring(current, key).Should().BeFalse();
        await config.SaveAsync(new() { Dashboard = new(key, null, DashboardSettings.Revision(address), true) });
        DashboardSettings.Monitoring(current, key).Should().BeTrue();
        DashboardSettings.Destination(current, key).Should().Be(address);
        using (var reopened = CreateServices(path))
            DashboardSettings.Monitoring(reopened.GetRequiredService<IConfiguration>(), key).Should().BeTrue();
        Func<Task> stale = () => config.SaveAsync(update);
        await stale.Should().ThrowAsync<InvalidOperationException>();
        await config.SaveAsync(new() { Dashboard = new(key, "", DashboardSettings.Revision(address)) });
        DashboardSettings.Destination(current, key).Should().BeNull();
        using var restarted = CreateServices(path);
        var reloaded = restarted.GetRequiredService<IConfiguration>();
        DashboardSettings.Destination(reloaded, key).Should().BeNull();
        DashboardSettings.Monitoring(reloaded, key).Should().BeFalse();
        DashboardSettings.Destination(reloaded, "magpie-page-other").Should().Be("http://other/");
    }

    [TestMethod]
    public async Task MagpieBunPathPersistsAndCanReturnToAutomaticDiscovery()
    {
        var path = TestPath();
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid().ToString("N")));
        var bun = Path.Combine(directory.FullName, OperatingSystem.IsWindows() ? "bun.exe" : "bun");
        File.WriteAllText(path, "{\"Plugins\":{\"Execution\":{\"DrainTimeout\":\"00:00:05\"}}}");
        using var services = CreateServices(path);
        var config = services.GetRequiredService<ConfigFileService>();
        config.Get().Magpie.BunPath.Should().BeEmpty();
        Func<Task> invalid = () => config.SaveAsync(new() { Magpie = new(bun) });
        await invalid.Should().ThrowAsync<ArgumentException>();
        File.WriteAllText(bun, "");
        var saved = await config.SaveAsync(new() { Magpie = new(bun) });
        saved.Magpie.ResolvedPath.Should().Be(bun);
        await config.SaveAsync(new() { Appearance = new() { Theme = "minimal" } });
        using var restarted = CreateServices(path);
        var reloaded = restarted.GetRequiredService<ConfigFileService>();
        reloaded.Get().Magpie.BunPath.Should().Be(bun);
        File.Delete(bun);
        reloaded.Get().Magpie.Error.Should().Contain("找不到");
        var cleared = await reloaded.SaveAsync(new() { Magpie = new("") });
        cleared.Magpie.BunPath.Should().BeEmpty();
        JsonNode.Parse(File.ReadAllText(path))!["Plugins"]!["Execution"]!["DrainTimeout"]!.ToString().Should().Be("00:00:05");
    }

    [TestMethod]
    public async Task MagpieCheckinStartTimePersistsNormalizesAndValidates()
    {
        var path = TestPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var services = CreateServices(path))
        {
            var config = services.GetRequiredService<ConfigFileService>();
            var current = services.GetRequiredService<IConfiguration>();
            config.Get().Magpie.CheckinStartTime.Should().Be("10:00");
            var saved = await config.SaveAsync(new() { Magpie = new(CheckinStartTime: "8:30") });
            saved.Magpie.CheckinStartTime.Should().Be("08:30");
            current[MagpieCheckinSchedule.ConfigKey].Should().Be("08:30");
            await config.SaveAsync(new() { Appearance = new() { Theme = "default" } });
            config.Get().Magpie.CheckinStartTime.Should().Be("08:30");
            var original = File.ReadAllText(path);
            Func<Task> invalid = () => config.SaveAsync(new() { Magpie = new(CheckinStartTime: "24:00") });
            await invalid.Should().ThrowAsync<ArgumentException>();
            File.ReadAllText(path).Should().Be(original);
            config.Get().Magpie.CheckinStartTime.Should().Be("08:30");
        }
        using (var restarted = CreateServices(path))
        {
            var reloaded = restarted.GetRequiredService<ConfigFileService>();
            reloaded.Get().Magpie.CheckinStartTime.Should().Be("08:30");
            var cleared = await reloaded.SaveAsync(new() { Magpie = new(CheckinStartTime: "") });
            cleared.Magpie.CheckinStartTime.Should().Be("10:00");
        }
        JsonNode.Parse(File.ReadAllText(path))!["Plugins"]!["Magpie"]!["CheckinStartTime"]!
            .GetValue<string>().Should().Be("10:00");
    }

    [TestMethod]
    public async Task ThemePersistsAcrossReloadAndUnrelatedUpdates()
    {
        var path = TestPath();
        using (var services = CreateServices(path))
        {
            var config = services.GetRequiredService<ConfigFileService>();
            config.Get().Appearance.Theme.Should().Be("minimal");
            config.Get().Appearance.ColorMode.Should().Be("light");
            config.EnsureCreated();
            var dark = await config.SaveAsync(new() { Appearance = new() { ColorMode = "dark" } });
            dark.Appearance.Should().Be(new ConfigAppearanceSnapshot("minimal", "dark"));
            var saved = await config.SaveAsync(new() { Appearance = new() { Theme = "default" } });
            saved.Appearance.Theme.Should().Be("default");
            (await config.SaveAsync(new() { Database = new() { Path = "test.db" } })).Appearance.Theme.Should().Be("default");
        }
        using var restarted = CreateServices(path);
        var reloaded = restarted.GetRequiredService<ConfigFileService>();
        reloaded.Get().Appearance.Theme.Should().Be("default");
        reloaded.Get().Appearance.ColorMode.Should().Be("dark");
        JsonNode.Parse(File.ReadAllText(path))!["Appearance"]!["Theme"]!.GetValue<string>().Should().Be("default");
        (await reloaded.SaveAsync(new() { Appearance = new() { Theme = "minimal" } })).Appearance.Theme.Should().Be("minimal");
        reloaded.Get().Appearance.ColorMode.Should().Be("dark");
        (await reloaded.SaveAsync(new() { Appearance = new() { ColorMode = "light" } })).Appearance.Should().Be(new ConfigAppearanceSnapshot("minimal", "light"));
    }

    [TestMethod]
    public async Task PluginOrderPersistsDeduplicatesAndRejectsInvalidKeys()
    {
        var path = TestPath();
        File.WriteAllText(path, """{"Plugins":{"Execution":{"DrainTimeout":"00:00:05"}}}""");
        using (var services = CreateServices(path))
        {
            var config = services.GetRequiredService<ConfigFileService>();
            var current = services.GetRequiredService<IConfiguration>();
            await config.SaveAsync(new() { PluginOrder = new(["alpha", "alpha", "beta"]) });
            ConfigFileService.ReadPluginOrder(current).Should().Equal("alpha", "beta");
            var original = File.ReadAllText(path);
            Func<Task> invalid = () => config.SaveAsync(new() { PluginOrder = new(["Bad/Key"]) });
            await invalid.Should().ThrowAsync<ArgumentException>();
            File.ReadAllText(path).Should().Be(original);
        }
        using (var restarted = CreateServices(path))
        {
            var reloaded = restarted.GetRequiredService<ConfigFileService>();
            var current = restarted.GetRequiredService<IConfiguration>();
            ConfigFileService.ReadPluginOrder(current).Should().Equal("alpha", "beta");
            await reloaded.SaveAsync(new() { PluginOrder = new([]) });
            ConfigFileService.ReadPluginOrder(current).Should().BeEmpty();
        }
        var document = JsonNode.Parse(File.ReadAllText(path))!;
        document["Plugins"]!["Order"]!.AsArray().Should().BeEmpty();
        document["Plugins"]!["Execution"]!["DrainTimeout"]!.GetValue<string>().Should().Be("00:00:05");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("auto")]
    [DataRow("DARK")]
    public async Task UnsupportedColorModeDoesNotModifyConfiguration(string mode)
    {
        var path = TestPath();
        using var services = CreateServices(path);
        var config = services.GetRequiredService<ConfigFileService>();
        config.EnsureCreated();
        var original = File.ReadAllText(path);
        Func<Task> save = () => config.SaveAsync(new() { Appearance = new() { ColorMode = mode } });
        await save.Should().ThrowAsync<ArgumentException>();
        File.ReadAllText(path).Should().Be(original);
    }

    [TestMethod]
    [DataRow("dark")]
    [DataRow("")]
    [DataRow(null)]
    public async Task UnsupportedThemeDoesNotModifyConfiguration(string? theme)
    {
        var path = TestPath();
        using var services = CreateServices(path);
        var config = services.GetRequiredService<ConfigFileService>();
        config.EnsureCreated();
        var original = File.ReadAllText(path);
        Func<Task> save = () => config.SaveAsync(new() { Appearance = new() { Theme = theme } });
        await save.Should().ThrowAsync<ArgumentException>();
        File.ReadAllText(path).Should().Be(original);
        config.Get().Appearance.Theme.Should().Be("minimal");
    }

    [TestMethod]
    public async Task LegacyDatabasePathUpdatePreservesConfiguredLogPath()
    {
        var path = TestPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"Database\":{\"Path\":\"business.db\",\"LogPath\":\"custom-logs.db\"}}");
        using var services = CreateServices(path);
        var config = services.GetRequiredService<ConfigFileService>();
        (await config.SaveAsync(new() { Database = new() { Path = "changed.db" } })).Database.LogPath
            .Should().Be(Path.GetFullPath("custom-logs.db"));
        JsonNode.Parse(File.ReadAllText(path))!["Database"]!["LogPath"]!.GetValue<string>().Should().Be("custom-logs.db");
    }

    private static string TestPath() => Path.Combine(AppContext.BaseDirectory, "test-data", $"appearance-{Guid.NewGuid():N}.json");

    private static ServiceProvider CreateServices(string path)
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(path, optional: true, reloadOnChange: false).Build();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.ClearProviders());
        services.AddSingleton<IConfiguration>(configuration);
        services.Configure<AuthOptions>(configuration.GetSection("Auth"));
        services.Configure<DatabaseOptions>(configuration.GetSection("Database"));
        services.Configure<RedisOptions>(configuration.GetSection("Redis"));
        services.Configure<LogRetentionOptions>(configuration.GetSection("Logging"));
        services.Configure<PluginLogOptions>(configuration.GetSection("Logging"));
        services.Configure<AppearanceOptions>(configuration.GetSection("Appearance"));
        services.AddSingleton<ApiKeyService>();
        services.AddSingleton(provider => new ConfigFileService(configuration,
            provider.GetRequiredService<IOptionsMonitor<AuthOptions>>(),
            provider.GetRequiredService<IOptionsMonitor<DatabaseOptions>>(),
            provider.GetRequiredService<IOptionsMonitor<RedisOptions>>(),
            provider.GetRequiredService<IOptionsMonitor<LogRetentionOptions>>(),
            provider.GetRequiredService<IOptionsMonitor<PluginLogOptions>>(),
            provider.GetRequiredService<ApiKeyService>(),
            provider.GetRequiredService<ILogger<ConfigFileService>>(),
            provider.GetRequiredService<IOptionsMonitor<AppearanceOptions>>()) { FilePath = path });
        return services.BuildServiceProvider();
    }
}
