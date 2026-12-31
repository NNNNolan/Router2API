using System.Text.Json.Nodes;

namespace Router.Host.Plugins.Magpie;

/// <summary>从 package.json 计算 Magpie 页面与后台运行能力，不依赖目录 ID 前缀。</summary>
internal static class MagpieManifest
{
    private static readonly string[] IndexFiles = ["index.ts", "index.tsx", "index.js", "index.mjs", "index.cjs"];

    internal static bool AllowsPermission(string permission) =>
        permission is "usage:summary" or "usage:day" or "providers:list";

    internal static bool HasPage(JsonObject package) =>
        package["magpie"]?["page"] is JsonObject page && page["file"] is not null;

    internal static bool HasRunnableEntry(string root, JsonObject package)
    {
        var rootPath = Path.GetFullPath(root);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var path in HostEntryPaths(package))
        {
            if (!PluginReleaseService.SafeArchivePath(path)) continue;
            var full = Path.GetFullPath(Path.Combine(rootPath, path.Replace('/', Path.DirectorySeparatorChar)));
            if (full.StartsWith(rootPath + Path.DirectorySeparatorChar, comparison) && File.Exists(full)) return true;
        }
        return IndexFiles.Any(file => File.Exists(Path.Combine(root, file)));
    }

    internal static IEnumerable<string> HostEntryPaths(JsonObject package)
    {
        var exports = package["exports"] as JsonObject;
        var entries = new[] { package["main"], exports?["."], exports?["./server"], package["exports"] as JsonValue };
        foreach (var entry in entries)
        {
            var value = entry is JsonObject map ? map["import"] ?? map["default"] : entry;
            if (value is null) continue;
            var path = value.GetValue<string>().Trim();
            if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
            yield return path;
        }
    }

    internal static void RemoveHostEntries(string root)
    {
        if (!File.Exists(Path.Combine(root, "package.json"))) return;
        var package = PluginReleaseService.ReadMagpieManifest(root);
        var rootPath = Path.GetFullPath(root);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var path in HostEntryPaths(package))
        {
            if (!PluginReleaseService.SafeArchivePath(path)) continue;
            var full = Path.GetFullPath(Path.Combine(rootPath, path.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(rootPath + Path.DirectorySeparatorChar, comparison)) continue;
            if (File.Exists(full)) File.Delete(full);
        }
    }

    internal static string? GatewayPath(string root, JsonObject package)
    {
        var hooks = package["magpie"]?["hooks"];
        var value = hooks switch
        {
            JsonValue text when text.TryGetValue<string>(out var path) => path,
            JsonObject map => (map["file"] ?? map["entry"] ?? map["path"])?.ToString(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(value)) return null;
        var relative = value.Trim();
        if (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
        if (!PluginReleaseService.SafeArchivePath(relative))
            throw new InvalidDataException("Magpie 钩子入口必须位于插件目录内。");
        var rootPath = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(rootPath, relative.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(rootPath + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("Magpie 钩子入口必须位于插件目录内。");
        return File.Exists(full) ? full : throw new InvalidDataException("找不到 Magpie 钩子入口。");
    }

    internal static bool NeedsBackend(string root, JsonObject package)
    {
        var magpie = package["magpie"] as JsonObject;
        return HasRunnableEntry(root, package) || GatewayPath(root, package) is not null ||
            magpie?["middleware"] is not null || magpie?["agent"] is not null ||
            magpie?["privacyModels"] is not null || magpie?["privacyRules"] is not null;
    }

    internal static bool IsDashboard(JsonObject package)
    {
        if (MagpiePageLoader.UsesExternalDashboard(package["name"]?.ToString())) return true;
        return package["magpie"]?["options"] is JsonObject options &&
            options["dashboardUrl"] is JsonValue url && url.TryGetValue<string>(out _);
    }

    internal static int? DefaultPort(JsonObject package) => package["name"]?.ToString() switch
    {
        "magpie-workbuddy-tasks" => 4390,
        "magpie-workbuddy-plus" => 3439,
        _ => null
    };

    internal static async Task<MagpiePage> ReadPageAsync(string root, JsonObject package,
        string fallbackTitle, CancellationToken cancellationToken)
    {
        var magpie = package["magpie"] as JsonObject
            ?? throw new InvalidDataException("找不到 Magpie 页面入口。");
        var page = magpie["page"] as JsonObject
            ?? throw new InvalidDataException("找不到 Magpie 页面入口。");
        if (page["service"] is not null)
            throw new InvalidDataException("不支持依赖本地服务的 Magpie 页面入口。");
        var permissions = magpie["permissions"] is JsonArray declared
            ? declared.Select(p => p?.GetValue<string>() ?? "").ToArray()
            : [];
        if (permissions.Any(permission => !AllowsPermission(permission)))
            throw new InvalidDataException("该页面请求了额外的宿主读取权限。");
        var options = magpie["options"] as JsonObject ?? new JsonObject();
        var dashboard = IsDashboard(package);
        var requiresBackend = NeedsBackend(root, package);
        var title = MagpiePageLoader.Title(package, fallbackTitle);
        var defaultPort = DefaultPort(package);
        if (MagpiePageLoader.UsesExternalDashboard(package["name"]?.ToString()))
            return new MagpiePage("", [], permissions, options, PageOnly: true, HasDashboard: true, HasRealPage: false,
                RequiresBackend: requiresBackend, ExternalTitle: title, DefaultPort: defaultPort);

        var file = page["file"]?.ToString();
        if (file is null || !file.StartsWith("page/", StringComparison.Ordinal) ||
            !file.EndsWith(".html", StringComparison.Ordinal) || !PluginReleaseService.SafeArchivePath(file))
            throw new InvalidDataException("不支持该页面入口");
        var rootPath = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(rootPath, file.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.StartsWith(rootPath + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("不支持该页面入口");
        var info = new FileInfo(path);
        if (!info.Exists) throw new InvalidDataException("找不到 Magpie 页面入口。");
        if (info.Length > 1 << 20) throw new InvalidDataException("Magpie 页面超过 1 MiB。");

        var html = await File.ReadAllTextAsync(path, cancellationToken);
        var directory = Path.GetDirectoryName(path)!;
        var files = new Dictionary<string, string>();
        long budget = 8 << 20;
        foreach (var asset in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (Path.GetExtension(asset) is not (".js" or ".css" or ".svg" or ".png" or ".jpg" or ".webp")) continue;
            budget -= new FileInfo(asset).Length;
            if (budget < 0) throw new InvalidDataException("Magpie 页面资源超过 8 MiB。");
            var relative = Path.GetRelativePath(directory, asset).Replace('\\', '/');
            files[relative] = Convert.ToBase64String(await File.ReadAllBytesAsync(asset, cancellationToken));
        }
        return new MagpiePage(html, files, permissions, options, PageOnly: !requiresBackend, HasDashboard: dashboard, HasRealPage: true,
            RequiresBackend: requiresBackend, DefaultPort: defaultPort);
    }
}
