using System.Text.Json.Nodes;
using Router.Contracts.Plugins;

namespace Router.Host.Plugins.Magpie;

internal sealed record MagpiePage(string Html, Dictionary<string, string> Files, string[] Permissions, JsonObject Options,
    bool PageOnly, bool HasDashboard = false, bool HasRealPage = true, bool RequiresBackend = false,
    string? ExternalTitle = null, int? DefaultPort = null);

/// <summary>没有后台入口的纯页面包由宿主直接读取 iframe 资源，不需要 Bun。</summary>
internal sealed class MagpiePageLoader : IPluginPackageLoader
{
    public string Runtime => "magpie-page";
    internal static bool IsPage(string id) => id.StartsWith("magpie-page-", StringComparison.Ordinal);
    public bool CanLoad(string sourceDirectory, string name) => IsPage(name) &&
        File.Exists(Path.Combine(sourceDirectory, "package.json")) && !File.Exists(Path.Combine(sourceDirectory, "plugin.json")) &&
        PluginReleaseService.ReadMagpieManifest(sourceDirectory) is { } package &&
        MagpieManifest.HasPage(package) && !MagpieManifest.NeedsBackend(sourceDirectory, package);

    internal static string Title(JsonObject package, string fallback)
    {
        var page = package["magpie"]?["page"];
        return (page?["titles"]?["zh"] ?? page?["title"])?.GetValue<string>() ?? fallback;
    }

    internal static bool ReadsUsage(JsonObject package) => package["magpie"]?["permissions"] is JsonArray permissions &&
        permissions.Any(p => p?.ToString() is { } permission && MagpieManifest.AllowsPermission(permission));

    // Plus 的页面依赖后台写入的 data.js，发行包没有可单独运行的静态入口。
    internal static bool UsesExternalDashboard(string? packageName) => packageName == "magpie-workbuddy-plus";

    internal static bool IsDashboard(JsonObject package) => MagpieManifest.IsDashboard(package);

    internal static string? Unsupported(JsonObject package)
    {
        var magpie = package["magpie"] as JsonObject;
        if (magpie?["page"]?["service"] is not null) return "不支持依赖本地服务的 Magpie 页面。";
        if (magpie?["permissions"] is JsonArray permissions &&
            permissions.Any(permission => permission?.ToString() is not { } value || !MagpieManifest.AllowsPermission(value)))
            return "该页面请求了额外的宿主读取权限。";
        return null;
    }

    public async Task<LoadedPlugin> LoadAsync(string name, string sourceDirectory, string snapshotDirectory, CancellationToken cancellationToken)
    {
        await PluginCatalog.CopyMagpieAsync(sourceDirectory, snapshotDirectory, cancellationToken);
        var entry = PluginReleaseService.InspectMagpie(snapshotDirectory, out var package);
        if (entry.Id != name || entry.Runtime != Runtime) throw new InvalidDataException("Magpie 页面包与目录不匹配。");
        var content = await MagpieManifest.ReadPageAsync(snapshotDirectory, package, entry.Name, cancellationToken);
        var mainPage = content.HasRealPage
            ? new PluginMainPage(entry.Name, content.Html, entry.Version)
            : null;
        var plugin = new LoadedPlugin(name, entry.Version, Runtime, [], [], mainPage)
        {
            Description = entry.Description,
            MagpiePage = content
        };
        plugin.Validate();
        return plugin;
    }
}
