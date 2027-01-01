using FluentAssertions;
using Router.Contracts.Domain;
using Router.Contracts.Plugins;
using Router.Host.Plugins.Magpie;

namespace Router.Tests;

[TestClass]
public sealed class MagpieModelFilterTests
{
    [TestMethod]
    public async Task StoreDefaultsToAllAndPersistsSelectedAndNoneFilters()
    {
        var directory = NewDirectory();
        try
        {
            var store = new MagpieModelFilterStore(directory);
            (await store.GetAsync("magpie-demo", "alpha", CancellationToken.None)).Should().Be(MagpieModelFilter.All);

            var selected = await store.SetAsync(
                "magpie-demo", "alpha", ["model-b", "model-a"], noModels: false, CancellationToken.None);
            var none = await store.SetAsync(
                "magpie-demo", "beta", [], noModels: true, CancellationToken.None);

            selected.Models.Should().Equal("model-b", "model-a");
            selected.NoModels.Should().BeFalse();
            none.NoModels.Should().BeTrue();

            var reloaded = new MagpieModelFilterStore(directory);
            (await reloaded.GetAsync("magpie-demo", "alpha", CancellationToken.None)).Should().BeEquivalentTo(selected);
            (await reloaded.GetAsync("magpie-demo", "beta", CancellationToken.None)).Should().BeEquivalentTo(none);

            var snapshot = await reloaded.SnapshotAsync(CancellationToken.None);
            snapshot["magpie-demo"]!["alpha"]!["models"]!.AsArray().Select(item => item!.GetValue<string>())
                .Should().Equal("model-b", "model-a");
            snapshot["magpie-demo"]!["beta"]!["noModels"]!.GetValue<bool>().Should().BeTrue();
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(Path.Combine(directory, "model-filters.json"))
                    .Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally { Cleanup(directory); }
    }

    [TestMethod]
    [DataRow("""{"broken":""")]
    [DataRow("""{"magpie-demo":{"alpha":{"models":[],"noModels":true,"extra":1}}}""")]
    [DataRow("""{"magpie-demo":{"alpha":{"models":["a"],"noModels":true}}}""")]
    [DataRow("""{"magpie-demo":{"alpha":{"models":["a","a"],"noModels":false}}}""")]
    [DataRow("""{"magpie-demo":{"alpha":{"models":["a\nb"],"noModels":false}}}""")]
    [DataRow("""{"magpie-demo":{"alpha":{"models":"a","noModels":false}}}""")]
    public async Task InvalidStoredConfigurationFailsClosed(string json)
    {
        var directory = NewDirectory();
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "model-filters.json"), json);
            var store = new MagpieModelFilterStore(directory);

            await store.Invoking(item => item.GetAsync("magpie-demo", "alpha", CancellationToken.None))
                .Should().ThrowAsync<InvalidDataException>();
        }
        finally { Cleanup(directory); }
    }

    [TestMethod]
    public async Task UpdatesRejectConflictsAndInvalidModelIds()
    {
        var directory = NewDirectory();
        try
        {
            var store = new MagpieModelFilterStore(directory);
            await store.Invoking(item => item.SetAsync(
                    "magpie-demo", "alpha", ["a"], noModels: true, CancellationToken.None))
                .Should().ThrowAsync<ArgumentException>();
            await store.Invoking(item => item.SetAsync(
                    "magpie-demo", "alpha", ["a", "a"], noModels: false, CancellationToken.None))
                .Should().ThrowAsync<ArgumentException>();
            await store.Invoking(item => item.SetAsync(
                    "magpie-demo", "alpha", [new string('x', 257)], noModels: false, CancellationToken.None))
                .Should().ThrowAsync<ArgumentException>();
            (await store.GetAsync("magpie-demo", "alpha", CancellationToken.None))
                .Should().Be(MagpieModelFilter.All);
        }
        finally { Cleanup(directory); }
    }

    [TestMethod]
    public async Task ModelFilterControlsDiscoveryAndDirectCalls()
    {
        var models = new[]
        {
            new ModelDescriptor("model-a", "A"),
            new ModelDescriptor("model-b", "B"),
            new ModelDescriptor("model-c", "C")
        };
        MagpiePlatformTerminal.ApplyFilter(models, MagpieModelFilter.All)
            .Select(model => model.Id).Should().Equal("model-a", "model-b", "model-c");
        MagpiePlatformTerminal.ApplyFilter(models, new MagpieModelFilter(["model-c", "missing", "model-a"], false))
            .Select(model => model.Id).Should().Equal("model-c", "model-a");
        MagpiePlatformTerminal.ApplyFilter(models, new MagpieModelFilter([], true)).Should().BeEmpty();

        MagpiePlatformTerminal.CheckModelFilter("model-b", MagpieModelFilter.All).Should().BeNull();
        var blocked = MagpiePlatformTerminal.CheckModelFilter(
            "model-b", new MagpieModelFilter(["model-a"], false))!;
        blocked.Response.StatusCode.Should().Be(403);
        blocked.Response.ErrorType.Should().Be("magpie_model_filtered");
        blocked.Attempt.Decision!.FailureKind.Should().Be(PluginFailureKind.Upstream);
        blocked.Attempt.Decision.Retry.Should().Be(PluginRetryAction.None);
        blocked.Attempt.Decision.AccountAction.Should().Be(PluginAccountAction.None);
        blocked.Attempt.Decision.ProxyAction.Should().Be(PluginProxyAction.None);
        blocked.Response.Error.Should().Contain("model-b");
    }

    [TestMethod]
    public async Task ConcurrentUpdatesPreserveOtherProviders()
    {
        var directory = NewDirectory();
        try
        {
            var store = new MagpieModelFilterStore(directory);
            await Task.WhenAll(Enumerable.Range(0, 12).Select(index => store.SetAsync(
                "magpie-demo", $"provider-{index:D2}", [$"model-{index}"], false, CancellationToken.None)));

            var snapshot = await store.SnapshotAsync(CancellationToken.None);
            snapshot["magpie-demo"]!.AsObject().Count.Should().Be(12);
        }
        finally { Cleanup(directory); }
    }

    private static string NewDirectory()
        => Path.Combine(AppContext.BaseDirectory, "test-data", $"magpie-model-filter-{Guid.NewGuid():N}");

    private static void Cleanup(string directory)
    {
        try { if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
    }
}
