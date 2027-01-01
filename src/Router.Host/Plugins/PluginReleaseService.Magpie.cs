using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Router.Contracts.Host;
using Router.Host.Plugins.Magpie;

namespace Router.Host.Plugins;

internal sealed record MagpieListing(string Id, string Package, string Name, string Description, string[] Providers,
    string Kind, string Version, string? Unsupported, bool ReadsUsage, string Revision,
    [property: System.Text.Json.Serialization.JsonIgnore] string? Url = null,
    string? Repository = null, int Stars = 0, bool PageOnly = false, bool RequiresBackend = false);

public sealed partial class PluginReleaseService
{
    private const string Scope = "@magpie-community/";

    private static bool ValidVersion(string version) => Regex.IsMatch(version, @"^[0-9][a-zA-Z0-9.+-]{0,63}\z", RegexOptions.CultureInvariant);

    private static string? MagpieId(string? name, bool page = false)
    {
        if (name is null || name.Length > 214 || !Regex.IsMatch(name, @"^(@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*\z")) return null;
        var slug = name.StartsWith(Scope, StringComparison.Ordinal) ? name[Scope.Length..] : name.TrimStart('@').Replace('/', '.');
        if (page && !slug.StartsWith("page-", StringComparison.Ordinal)) slug = "page-" + slug;
        // 包名本身已带 magpie- 前缀时不再叠加，例如 magpie-workbuddy-tasks。
        var id = slug.StartsWith("magpie-", StringComparison.Ordinal) ? slug : "magpie-" + slug;
        if (id.Length > 64)
            id = id[..47] + "-" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)))[..16];
        return SafeId(id) ? id : null;
    }

    private static string ManifestKind(JsonObject manifest)
    {
        var magpie = manifest["magpie"] as JsonObject;
        var name = manifest["name"]?.ToString();
        var runs = HasHostEntry(manifest);
        if (magpie?["agent"] is not null) return "agent";
        if (MagpieManifest.HasPage(manifest) &&
            (HasKeyword(manifest, "magpie-page") || MagpiePageLoader.UsesExternalDashboard(name))) return "page";
        if (!runs && magpie?["middleware"] is not null) return "middleware";
        if (!runs && (magpie?["privacyModels"] is not null || magpie?["privacyRules"] is not null)) return "privacy";
        if (MagpieManifest.HasPage(manifest) && !runs) return "page";
        if (HasKeyword(manifest, "magpie-tools") || IsToolKind(manifest)) return "tools";
        return "provider";
    }

    private static bool HasHostEntry(JsonObject manifest) => manifest["main"] is not null || manifest["exports"] is not null;

    private static bool HasKeyword(JsonObject manifest, string keyword) =>
        manifest["keywords"] is JsonArray tags && tags.Any(tag => tag?.ToString() == keyword);

    private static bool IsToolKind(JsonObject manifest) =>
        manifest["toolKind"] is JsonValue value && value.TryGetValue<bool>(out var tool) && tool;

    private static bool SupportsKind(JsonObject manifest, string kind)
    {
        var magpie = manifest["magpie"] as JsonObject;
        return kind switch
        {
            "page" => MagpieManifest.HasPage(manifest),
            "provider" => HasHostEntry(manifest) || ManifestKind(manifest) == "provider",
            "tools" => HasKeyword(manifest, "magpie-tools") || IsToolKind(manifest),
            "middleware" => magpie?["middleware"] is not null || magpie?["gateway"] is not null || magpie?["hooks"] is not null,
            "agent" => magpie?["agent"] is not null,
            "privacy" => magpie?["privacyModels"] is not null || magpie?["privacyRules"] is not null,
            _ => false
        };
    }

    private static string? UnsupportedKind(string kind) => kind switch
    {
        "provider" or "page" or "tools" => null,
        "middleware" => "暂不支持同步中间件插件。",
        "agent" => "暂不支持 Agent 插件。",
        "privacy" => "暂不支持隐私规则插件。",
        _ => "不支持该插件类型"
    };

    private static MagpieListing Listing(JsonObject manifest, string revision, string url, string? catalogKind = null)
    {
        var name = manifest["name"]?.ToString();
        var version = manifest["version"]?.ToString();
        var kind = catalogKind ?? ManifestKind(manifest);
        var page = kind == "page";
        if (MagpieId(name, page) is not { } id || version is null || !ValidVersion(version))
            throw new InvalidDataException("无效的 Magpie 包名或版本。");
        return new(id, name!, MagpieManifest.HasPage(manifest) ? MagpiePageLoader.Title(manifest, name!) : name!, manifest["description"]?.ToString() ?? "", [],
            kind, version, page ? MagpiePageLoader.Unsupported(manifest) : UnsupportedKind(kind),
            page && MagpiePageLoader.ReadsUsage(manifest), revision, url,
            PageOnly: page && MagpiePageLoader.UsesExternalDashboard(name),
            RequiresBackend: HasHostEntry(manifest));
    }

    internal static JsonObject ReadMagpieManifest(string root)
    {
        var file = new FileInfo(Path.Combine(root, "package.json"));
        if (!file.Exists || file.Length > 65536) throw new InvalidDataException("无效的 Magpie package.json。");
        return ParseMetadata(File.ReadAllBytes(file.FullName));
    }

    internal static PluginReleaseEntry InspectMagpie(string root, out JsonObject pkg, string? catalogKind = null)
    {
        pkg = ReadMagpieManifest(root);
        var kind = catalogKind is not null && SupportsKind(pkg, catalogKind) ? catalogKind : ManifestKind(pkg);
        if (UnsupportedKind(kind) is { } unsupported) throw new InvalidDataException(unsupported);
        var id = MagpieId(pkg["name"]?.GetValue<string>(), kind == "page");
        var version = pkg["version"]?.GetValue<string>();
        if (id is null || string.IsNullOrWhiteSpace(version) || version.Length > 64 ||
            File.Exists(Path.Combine(root, "plugin.json")) || Directory.EnumerateFiles(root, "*.dll").Any())
            throw new InvalidDataException("请上传单个带有合法包名和版本的 Magpie 插件包。");
        if (MagpieManifest.HasPage(pkg))
        {
            if (MagpiePageLoader.Unsupported(pkg) is { } pageUnsupported)
                throw new InvalidDataException(pageUnsupported);
            if (pkg["magpie"]!["page"]!["file"]?.ToString() is not { } file || !file.StartsWith("page/", StringComparison.Ordinal) ||
                !file.EndsWith(".html", StringComparison.Ordinal) || !SafeArchivePath(file))
                throw new InvalidDataException("不支持该页面入口");
            if (!File.Exists(Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar))))
                throw new InvalidDataException("找不到 Magpie 页面入口。");
        }
        foreach (var path in MagpieManifest.HostEntryPaths(pkg))
            if (!SafeArchivePath(path)) throw new InvalidDataException("Magpie 入口必须位于插件目录内。");
        var runtime = MagpieManifest.NeedsBackend(root, pkg) ? "magpie" : "magpie-page";
        if (runtime == "magpie-page" && !MagpieManifest.HasPage(pkg))
            throw new InvalidDataException("找不到 Magpie 页面入口。");
        var name = kind == "page" || MagpieManifest.HasPage(pkg) ? MagpiePageLoader.Title(pkg, id) : id;
        return new(id, name, pkg["description"]?.GetValue<string>() ?? "", runtime, version, "", "", 0);
    }

    private async Task<List<MagpieListing>> ReadRegistryAsync(MagpieSource source, CancellationToken token)
    {
        var registry = ParseMetadata(await DownloadAsync(MarketUrl(source.Registry!), 4 << 20, token));
        if (registry["plugins"] is not JsonArray plugins) throw new InvalidDataException("Magpie 索引缺少插件列表。");
        JsonObject? packages = null;
        if (source.Index is not null)
        {
            var dist = ParseMetadata(await DownloadAsync(MarketUrl(source.Index), 32 << 20, token));
            packages = dist["packages"] as JsonObject ?? throw new InvalidDataException("Magpie 缺少发行索引。");
        }
        var listings = new List<MagpieListing>();
        var names = new HashSet<string>();
        foreach (var item in plugins.OfType<JsonObject>())
        {
            var package = item["package"]?.GetValue<string>();
            // 与 Magpie Discover 同步，已撤回或暂停新装的社区包只向现有用户展示。
            if (source.Id == "community" && package is "@magpie-community/opencode-agy-cli-auth" or "@magpie-community/opencode-antigravity-auth" &&
                catalog.Get(MagpieId(package)!) is null) continue;
            var kind = CatalogKind(item);
            var providers = item["providers"] as JsonArray;
            if (kind is null || MagpieId(package, kind == "page") is not { } id || !names.Add(package!)) continue;
            var summary = item["summary"] as JsonObject;
            var name = item["name"]?.GetValue<string>() ?? package!;
            var entry = new MagpieListing(id, package!, name, (summary?["zh"] ?? summary?["en"])?.ToString() ?? "",
                providers?.OfType<JsonValue>().Select(p => p.GetValue<string>()).ToArray() ?? [], kind, "", UnsupportedKind(kind), false, "");
            if (packages is not null && entry.Unsupported is null)
            {
                if (packages[package!] is not JsonObject versions)
                {
                    listings.Add(entry with { Unsupported = "尚未发布安装包" });
                    continue;
                }
                var version = versions["latest"]?.GetValue<string>();
                if (version is null || !ValidVersion(version) || versions["versions"]?[version] is not JsonObject release ||
                    release["manifest"] is not JsonObject manifest || manifest["name"]?.ToString() != package || manifest["version"]?.ToString() != version ||
                    release["integrity"]?.ToString() is not { } integrity || !integrity.StartsWith("sha512-", StringComparison.Ordinal) ||
                    release["file"]?.ToString() is not { } file || !Regex.IsMatch(file, @"^tgz/[a-zA-Z0-9._+-]+\.tgz\z"))
                    throw new InvalidDataException($"{package} 发行信息不完整。");
                var releaseEntry = Listing(manifest, integrity, new Uri(new Uri(source.Index!), file).AbsoluteUri, kind);
                entry = SupportsKind(manifest, kind)
                    ? releaseEntry with { Name = kind == "page" ? releaseEntry.Name : name, Description = entry.Description, Providers = entry.Providers }
                    : entry with { Unsupported = UnsupportedKind(kind) ?? "发行包与目录类型不一致", Version = version };
            }
            listings.Add(entry);
        }
        if (listings.Count == 0) throw new InvalidDataException("Magpie 索引没有可用的插件。");
        return listings;
    }

    internal async Task<PluginDescriptor> InstallMagpieAsync(MagpieSelection request, CancellationToken token)
    {
        var item = await ResolveMagpieAsync(request, token);
        if (item.Unsupported is not null) throw new InvalidOperationException(item.Unsupported);
        if (item.Version != request.Version || item.Revision != request.Revision)
            throw new InvalidOperationException("市场版本已变更，请刷新后重试。");
        await _gate.WaitAsync(token);
        var work = Path.Combine(SubscriptionRoot, ".downloads", Guid.NewGuid().ToString("N"));
        try
        {
            var source = await SourceAsync(request.Source, token);
            var github = source.Id == "github";
            var spec = github ? RepositorySpec(request.Spec) : item.Package;
            var origin = new MagpieOrigin(source.Id, source.Name, spec);
            if (catalog.Get(item.Id) is not null && !request.Replace &&
                (await ReadStateAsync(token)).MagpieInstallations.GetValueOrDefault(item.Id) != origin)
                throw new InvalidOperationException("已安装插件的来源不同，请确认覆盖。");
            var archive = await DownloadAsync(item.Url!, MaxArchiveBytes, token);
            if (github)
            {
                using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
                await ExtractPackageAsync(zip, work, UploadPrefix(zip), token);
            }
            else
            {
                if ("sha512-" + Convert.ToBase64String(SHA512.HashData(archive)) != item.Revision)
                    throw new InvalidDataException("Magpie 安装包 SHA-512 校验失败。");
                await ExtractMagpieAsync(archive, work, token);
            }
            var entry = InspectMagpie(work, out var manifest, item.Kind);
            if (entry.Id != item.Id || entry.Version != item.Version || manifest["name"]?.ToString() != item.Package ||
                !SupportsKind(manifest, item.Kind) ||
                item.Kind == "page" && (item.ReadsUsage != MagpiePageLoader.ReadsUsage(manifest) ||
                    item.PageOnly != MagpiePageLoader.UsesExternalDashboard(manifest["name"]?.ToString())))
                throw new InvalidDataException("安装包与发行信息不一致。");
            return await InstallUnsubscribedAsync(entry, work, false, token, origin);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            finally { _gate.Release(); }
        }
    }

    private static JsonObject ParseMetadata(byte[] bytes)
    {
        try { return JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidDataException("无效的 Magpie 元数据。"); }
        catch (JsonException e) { throw new InvalidDataException("无法解析 Magpie 元数据。", e); }
    }

    private async Task<byte[]> DownloadAsync(string url, long limit, CancellationToken token)
    {
        using var client = clients.CreateClient("MagpieMarket");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Router2API/1.0");
        client.Timeout = TimeSpan.FromSeconds(30);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(client.Timeout);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var output = new MemoryStream();
        await CopyBoundedAsync(input, output, limit, timeout.Token);
        return output.ToArray();
    }

    internal static async Task ExtractMagpieAsync(byte[] archive, string root, CancellationToken token)
    {
        using var buffer = new MemoryStream(archive);
        await using var gzip = new GZipStream(buffer, CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        while (await tar.GetNextEntryAsync(cancellationToken: token) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                !entry.Name.StartsWith("package/", StringComparison.Ordinal) || !SafeArchivePath(entry.Name) ||
                !paths.Add(entry.Name) || paths.Count > 2000 || entry.Length > MaxExtractedBytes - total)
                throw new InvalidDataException("Magpie 安装包包含非法路径、链接或超限文件。");
            total += entry.Length;
            var path = Path.Combine(root, entry.Name[8..]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var file = new FileStream(path, FileMode.CreateNew))
            {
                if (entry.DataStream is { } data) await CopyBoundedAsync(data, file, entry.Length, token);
                if (file.Length != entry.Length) throw new InvalidDataException("Magpie 文件长度不匹配。");
            }
            ApplyUnixFileMode(path, entry.Mode);
        }
    }
}
