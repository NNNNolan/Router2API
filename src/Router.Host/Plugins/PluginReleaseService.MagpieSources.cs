using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Router.Host.Plugins.Magpie;

namespace Router.Host.Plugins;

internal sealed record MagpieSource(string Id, string Name, string? Registry = null, string? Index = null);
internal sealed record MagpieSourceInput(string Name, string Registry, string? Index = null);
internal sealed record MagpieOrigin(string Source, string Name, string Spec);
internal sealed record MagpieSources(MagpieSource[] Sources, Dictionary<string, MagpieOrigin> Installations);
internal sealed record MagpieSelection(string Source, string Spec, string? Version = null, string? Revision = null, bool Replace = false);

public sealed partial class PluginReleaseService
{
    private static readonly MagpieSource[] BuiltIn =
    [
        new("community", "Magpie 社区", "https://raw.githubusercontent.com/magpie-community/plugins/main/registry.json",
            "https://raw.githubusercontent.com/magpie-community/plugins/dist/index.json"),
        new("npm", "第三方 · npm"), new("github", "非官方插件 · GitHub")
    ];

    internal async Task<MagpieSources> SourcesAsync(CancellationToken token)
    {
        var state = await ReadStateAsync(token);
        return new([.. BuiltIn, .. state.MagpieSources], state.MagpieInstallations);
    }

    private async Task<MagpieSource> SourceAsync(string id, CancellationToken token) =>
        (await SourcesAsync(token)).Sources.SingleOrDefault(s => s.Id == id) ?? throw new ArgumentException("市场来源不存在，请刷新。");

    internal async Task<MagpieSource> AddSourceAsync(MagpieSourceInput input, CancellationToken token)
    {
        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 60 || name.Any(char.IsControl)) throw new ArgumentException("请输入 1–60 字的来源名称。");
        var registry = input.Registry?.Trim() ?? "";
        var index = input.Index?.Trim();
        if (!registry.Contains("://") || registry.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            var repo = RepositorySpec(registry);
            registry = $"https://raw.githubusercontent.com/{repo}/main/registry.json";
            if (string.IsNullOrEmpty(index)) index = $"https://raw.githubusercontent.com/{repo}/dist/index.json";
        }
        var source = new MagpieSource(Guid.NewGuid().ToString("N"), name, MarketUrl(registry),
            string.IsNullOrEmpty(index) ? null : MarketUrl(index));
        await ReadRegistryAsync(source, token);
        await _gate.WaitAsync(token);
        try
        {
            var state = await ReadStateAsync(token);
            if (BuiltIn.Concat(state.MagpieSources).Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                s.Registry == source.Registry && s.Index == source.Index)) throw new InvalidOperationException("来源名称或地址已存在。");
            state.MagpieSources.Add(source);
            await WriteStateAsync(state, token);
            return source;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> RemoveSourceAsync(string id, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var state = await ReadStateAsync(token);
            if (state.MagpieSources.RemoveAll(s => s.Id == id) == 0) throw new ArgumentException("只能移除已添加的自定义市场。");
            await WriteStateAsync(state, token);
            return true;
        }
        finally { _gate.Release(); }
    }

    private static string MarketUrl(string value)
    {
        if (value.Length > 1024 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.IsDefaultPort || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') ||
            uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length != 0 || !uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal))
            throw new ArgumentException("请输入无凭据、无查询参数的 HTTPS JSON 地址。");
        return uri.AbsoluteUri;
    }

    private static string RepositorySpec(string spec)
    {
        var repo = spec.Trim().TrimEnd('/');
        const string prefix = "https://github.com/";
        if (repo.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) repo = repo[prefix.Length..];
        if (repo.EndsWith(".git", StringComparison.Ordinal)) repo = repo[..^4];
        var parts = repo.Split('/');
        if (parts.Length != 2) throw new ArgumentException("请填写 GitHub 仓库 owner/repo。");
        ValidateRepository(parts[0], parts[1]);
        return repo;
    }

    internal async Task<List<MagpieListing>> MagpieMarketAsync(string sourceId, CancellationToken token)
    {
        if (sourceId == "tagged") return await ReadTaggedAsync(token);
        var source = await SourceAsync(sourceId, token);
        if (source.Registry is null) throw new ArgumentException("第三方插件由 Magpie tagged 目录提供。");
        return await ReadRegistryAsync(source, token);
    }

    internal async Task<JsonObject> MagpieStatsAsync(CancellationToken token)
    {
        var data = ParseMetadata(await DownloadAsync("https://usemagpie.ai/api/plugins/stats", 4 << 20, token));
        return data["plugins"] as JsonObject ?? throw new InvalidDataException("Magpie 热度数据无效。");
    }

    private static string? CatalogKind(JsonObject item) => item["kind"]?.ToString() switch
    {
        null or "" when MagpiePageLoader.UsesExternalDashboard(item["package"]?.ToString()) => "page",
        null or "" => item["toolKind"]?.GetValue<bool>() == true ? "tools" : "provider",
        "hooks" => "middleware",
        "provider" or "middleware" or "agent" or "tools" or "page" or "privacy" => item["kind"]!.ToString(),
        _ => null
    };

    private async Task<List<MagpieListing>> ReadTaggedAsync(CancellationToken token)
    {
        var data = ParseMetadata(await DownloadAsync("https://usemagpie.ai/api/plugins/tagged", 16 << 20, token));
        if (data["version"]?.GetValue<int>() != 1 || data["plugins"] is not JsonArray rows)
            throw new InvalidDataException("Magpie 第三方目录格式无效。");
        var listings = new List<MagpieListing>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.OfType<JsonObject>())
        {
            var package = row["package"]?.ToString();
            var spec = row["spec"]?.ToString();
            var repo = row["repo"]?.ToString();
            var kind = CatalogKind(row);
            if (kind is null || package is null || MagpieId(package, kind == "page") is not { } id ||
                repo is null || repo.Count(c => c == '/') != 1 || spec is null ||
                spec != package && spec != "github:" + repo || !seen.Add(spec)) continue;
            var summary = row["summary"] as JsonObject;
            var description = (summary?["zh"] ?? summary?["en"] ?? row["description"])?.ToString() ?? "";
            var unsupported = UnsupportedKind(kind);
            if (spec != package && !string.IsNullOrEmpty(row["dir"]?.ToString())) unsupported = "暂不支持仓库子目录";
            var external = MagpiePageLoader.UsesExternalDashboard(package);
            listings.Add(new(id, package, row["name"]?.ToString() ?? repo.Split('/')[1], description, [], kind,
                row["version"]?.ToString() ?? "", unsupported, false, "", Repository: spec == package ? null : repo,
                Stars: row["stars"]?.GetValue<int>() ?? 0, PageOnly: external, RequiresBackend: external));
        }
        if (listings.Count == 0) throw new InvalidDataException("Magpie 第三方目录没有有效插件。");
        return listings;
    }

    internal async Task<MagpieListing> ResolveMagpieAsync(MagpieSelection request, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.Spec) || request.Spec.Length > 256) throw new ArgumentException("请填写插件包名或仓库。");
        var source = await SourceAsync(request.Source, token);
        if (source.Id == "github")
        {
            var repo = RepositorySpec(request.Spec);
            var commit = ParseMetadata(await DownloadAsync($"https://api.github.com/repos/{repo}/commits/HEAD", 8 << 20, token));
            var sha = commit["sha"]?.ToString() ?? "";
            if (!Regex.IsMatch(sha, "^[0-9a-f]{40}$")) throw new InvalidDataException("GitHub 未返回有效提交。");
            var manifest = ParseMetadata(await DownloadAsync($"https://raw.githubusercontent.com/{repo}/{sha}/package.json", 65536, token));
            return Listing(manifest, sha, $"https://codeload.github.com/{repo}/zip/{sha}");
        }
        if (source.Registry is not null)
        {
            var item = (await ReadRegistryAsync(source, token)).SingleOrDefault(x => x.Package == request.Spec)
                ?? throw new ArgumentException("该插件不在指定市场中。");
            if (item.Unsupported is not null || item.Url is not null) return item;
        }
        var name = request.Spec.Trim();
        var version = string.IsNullOrEmpty(request.Version) ? "latest" : request.Version;
        var separator = name.LastIndexOf('@');
        if (separator > 0)
        {
            version = name[(separator + 1)..];
            name = name[..separator];
        }
        if (MagpieId(name) is null || version != "latest" && !ValidVersion(version))
            throw new ArgumentException("请输入 npm 包名，可附带 @版本号。");
        var path = name.Replace("/", "%2F", StringComparison.Ordinal);
        var pkg = ParseMetadata(await DownloadAsync($"https://registry.npmjs.org/{path}/{version}", 2 << 20, token));
        if (pkg["name"]?.ToString() != name || version != "latest" && pkg["version"]?.ToString() != version ||
            pkg["dist"]?["integrity"]?.ToString() is not { } integrity || !integrity.StartsWith("sha512-", StringComparison.Ordinal) ||
            !Uri.TryCreate(pkg["dist"]?["tarball"]?.ToString(), UriKind.Absolute, out var tar) ||
            tar.Scheme != "https" || tar.Host != "registry.npmjs.org" || !tar.IsDefaultPort || tar.UserInfo.Length != 0)
            throw new InvalidDataException("npm 发行信息缺失或安装包来源不符。");
        return Listing(pkg, integrity, tar.AbsoluteUri);
    }
}
