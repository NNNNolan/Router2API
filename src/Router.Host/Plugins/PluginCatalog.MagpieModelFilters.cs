using System.Text.Json.Nodes;
using Router.Host.Plugins.Magpie;

namespace Router.Host.Plugins;

internal sealed record MagpieModelFilterUpdate(string? Provider, string[]? Models, bool NoModels);

public sealed partial class PluginCatalog
{
    internal Task<JsonObject> MagpieModelFiltersAsync(CancellationToken token)
        => MagpieModelFilters.SnapshotAsync(token);

    internal async Task<JsonObject> MagpieModelFilterAsync(string id, CancellationToken token)
    {
        if (!SafePluginKey(id)) throw new ArgumentException("非法的插件标识。");
        MagpieHost host;
        RuntimePlugin plugin;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is null || !_plugins.TryGetValue(id, out var active) ||
                active.Descriptor.State != "Active" || active.Package is null ||
                active.Descriptor.Runtime != "magpie")
                throw new InvalidOperationException("请先启用该 Magpie 订阅插件。");
            host = _magpie;
            plugin = active;
            if (!plugin.TryEnterEndpoint())
                throw new InvalidOperationException("插件正在重载，请稍后重试。");
        }
        finally { _reloadLock.Release(); }
        try
        {
            var providers = new JsonArray();
            foreach (var platform in plugin.Package!.Platforms)
            {
                var row = await host.ProviderAsync(platform.Name, false, timeout.Token);
                if (!string.IsNullOrWhiteSpace(row["listError"]?.ToString()))
                    throw new InvalidOperationException("Magpie 上游模型查询失败，请检查登录状态和网络。");
                var filter = await MagpieModelFilters.GetAsync(id, platform.Name, timeout.Token);
                var models = new JsonArray();
                var rawModels = row["models"] as JsonArray ?? new JsonArray();
                foreach (var model in rawModels)
                {
                    if (model is not JsonObject item || item["id"]?.ToString() is not { Length: > 0 } modelId) continue;
                    models.Add(new JsonObject
                    {
                        ["id"] = modelId,
                        ["name"] = item["name"]?.ToString() ?? modelId,
                        ["context"] = item["context"]?.GetValue<int>() ?? 0,
                        ["reasoning"] = item["reasoning"]?.GetValue<bool>() == true,
                        ["free"] = item["free"]?.GetValue<bool>() == true
                    });
                }
                providers.Add(new JsonObject
                {
                    ["id"] = platform.Name,
                    ["name"] = host.DisplayNames.GetValueOrDefault(platform.Name, platform.DisplayName),
                    ["models"] = models,
                    ["filter"] = FilterJson(filter)
                });
            }
            return new JsonObject { ["pluginKey"] = id, ["providers"] = providers };
        }
        catch (PluginHostException)
        {
            throw new InvalidOperationException("无法读取该 Magpie 插件的模型列表。");
        }
        finally { plugin.ExitEndpoint(); }
    }

    internal async Task<JsonObject> SetMagpieModelFilterAsync(string id, MagpieModelFilterUpdate request, CancellationToken token)
    {
        if (!SafePluginKey(id) || string.IsNullOrWhiteSpace(request.Provider) || request.Provider.Length > 100)
            throw new ArgumentException("无效的 Magpie 模型范围参数。");
        var provider = request.Provider;
        await EnterCatalogAsync(token);
        try
        {
            if (_magpie is null || !_plugins.TryGetValue(id, out var active) ||
                active.Descriptor.State != "Active" || active.Package is null ||
                active.Descriptor.Runtime != "magpie" ||
                !active.Package.Platforms.Any(platform => platform.Name == provider))
                throw new InvalidOperationException("请先启用该 Magpie 插件及其中的提供方。");
        }
        finally { _reloadLock.Release(); }
        var filter = await MagpieModelFilters.SetAsync(id, provider, request.Models, request.NoModels, token);
        modelCatalog.Invalidate(provider);
        return FilterJson(filter, provider);
    }

    private static JsonObject FilterJson(MagpieModelFilter filter, string? provider = null)
    {
        var models = new JsonArray();
        foreach (var model in filter.Models) models.Add(model);
        var result = new JsonObject { ["models"] = models, ["noModels"] = filter.NoModels };
        if (provider is not null) result["provider"] = provider;
        return result;
    }
}
