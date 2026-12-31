using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Router.Contracts.Host;
using Router.Host.Plugins.JavaScript;

namespace Router.Host.Plugins;

public sealed partial class PluginReleaseService
{
    /// <summary>安装管理员上传的单插件 ZIP，替换同 ID 旧包并激活；失败由目录安装器回滚。</summary>
    public async Task<PluginDescriptor> UploadAsync(Stream input, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        var work = Path.Combine(SubscriptionRoot, ".uploads", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(work);
            var archivePath = Path.Combine(work, "package.zip");
            await using (var output = File.Create(archivePath))
                await CopyBoundedAsync(input, output, MaxArchiveBytes, token);
            var package = Path.Combine(work, "package");
            using (var zip = ZipFile.OpenRead(archivePath))
                await ExtractPackageAsync(zip, package, UploadPrefix(zip), token);
            var entry = await InspectPackageAsync(package, token);
            return await InstallUnsubscribedAsync(entry, package, true, token);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            finally { _gate.Release(); }
        }
    }

    private async Task<PluginDescriptor> InstallUnsubscribedAsync(PluginReleaseEntry entry, string package, bool activate,
        CancellationToken token, MagpieOrigin? origin = null)
    {
        var state = await ReadStateAsync(token);
        await catalog.InstallPackageAsync(entry, package, token, activate);
        // 本地或市场覆盖后解除 GitHub 发行版关联，保留仓库订阅。
        var changed = state.MagpieInstallations.Remove(entry.Id);
        if (origin is not null) state.MagpieInstallations[entry.Id] = origin;
        if (state.Installations.RemoveAll(item => item.PluginId.Equals(entry.Id, StringComparison.OrdinalIgnoreCase)) > 0 || changed || origin is not null)
            await WriteStateAsync(state, CancellationToken.None);
        return catalog.Get(entry.Id)!;
    }

    internal static string UploadPrefix(ZipArchive zip)
    {
        var files = zip.Entries.Where(entry => !entry.FullName.EndsWith('/')).Select(entry => entry.FullName).ToArray();
        if (files.Any(path => !path.Contains('/') && (path is "plugin.json" or "package.json" || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))))
            return "";
        var folders = files.Select(path => path.Split('/')[0]).Distinct(StringComparer.Ordinal).ToArray();
        if (folders.Length != 1 || files.Any(path => !path.Contains('/')))
            throw new InvalidDataException("ZIP must contain one plugin at its root or inside one top-level directory.");
        return folders[0] + "/";
    }

    internal async Task InstallPreparedPackageAsync(string package, PluginReleaseEntry release, CancellationToken token)
    {
        var actual = await InspectPackageAsync(package, token);
        if (release.Id != actual.Id || release.Runtime != actual.Runtime || !MatchesVersion(release, actual))
            throw new InvalidDataException("Plugin id, runtime or version does not match the release index.");
        await catalog.InstallPackageAsync(release with { Version = actual.Version }, package, token);
    }

    private static bool MatchesVersion(PluginReleaseEntry release, PluginReleaseEntry actual)
    {
        if (release.Version == actual.Version) return true;
        return actual.Runtime == "dotnet" && Version.TryParse(release.Version, out var version)
            && new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision)).ToString() == actual.Version;
    }

    private static async Task<PluginReleaseEntry> InspectPackageAsync(string package, CancellationToken token)
    {
        string? id = null, name = null, description = null, version = null, runtime = null;
        var manifestPath = Path.Combine(package, "plugin.json");
        if (Directory.EnumerateFiles(package, "plugin.json", SearchOption.AllDirectories)
            .Any(path => path != manifestPath))
            throw new InvalidDataException("Nested plugin packages are not supported; upload one plugin at a time.");
        if (!File.Exists(manifestPath) && File.Exists(Path.Combine(package, "package.json")) &&
            !Directory.EnumerateFiles(package, "*.dll").Any())
            return InspectMagpie(package, out _);
        if (File.Exists(manifestPath))
        {
            if (new FileInfo(manifestPath).Length > 64 * 1024)
                throw new InvalidDataException("Plugin manifest exceeds 64 KiB.");
            try
            {
                using var json = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, token),
                    new JsonDocumentOptions { MaxDepth = 16 });
                var root = json.RootElement;
                id = ReadString(root, "id");
                runtime = ReadString(root, "runtime");
                name = ReadString(root, "name");
                description = ReadString(root, "description");
                version = ReadString(root, "version");
                if (runtime is not ("jint" or "dotnet") || !SafeId(id ?? ""))
                    throw new InvalidDataException("Plugin manifest must declare a valid id and runtime (jint/dotnet).");
            }
            catch (JsonException exception) { throw new InvalidDataException("Invalid plugin.json.", exception); }
        }

        if (runtime == "jint")
        {
            if (Directory.EnumerateFiles(package, "*.dll").Any(path => ReadAssemblyIdentity(path) is not null))
                throw new InvalidDataException("ZIP mixes JavaScript and C# plugin entries.");
            // 验证 JS 清单和文件边界，不运行任何插件代码。
            try { (await JsPluginPackage.ReadAsync(package, id!, token)).PrepareModule(); }
            catch (Exception exception) when (exception is JsonException or FileNotFoundException or DirectoryNotFoundException)
            { throw new InvalidDataException("JS plugin manifest or required assets are invalid.", exception); }
        }
        else
        {
            // 只读 PE 元数据，识别 DLL 的 PlatformAdapter，不执行构造函数或模块初始化器。
            var candidates = new List<(string Path, string Id, string Version)>();
            foreach (var dll in Directory.EnumerateFiles(package, "*.dll"))
            {
                token.ThrowIfCancellationRequested();
                var identity = ReadAssemblyIdentity(dll);
                if (identity is { } found) candidates.Add((dll, found.Id, found.Version));
            }
            if (candidates.Count != 1)
                throw new InvalidDataException("ZIP must contain exactly one C# plugin assembly (private dependency DLLs are allowed).");
            var candidate = candidates[0];
            if (id is not null && id != candidate.Id)
                throw new InvalidDataException("Manifest id does not match the assembly PluginKey.");
            id = candidate.Id;
            runtime = "dotnet";
            version = candidate.Version;
            // 补齐无清单的 C# 包，并记录主程序集，避免多个依赖 DLL 导致 loader 无法识别入口。
            var manifest = File.Exists(manifestPath)
                ? JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, token))!.AsObject()
                : new JsonObject { ["id"] = id, ["runtime"] = runtime, ["name"] = name ?? id, ["version"] = version };
            manifest["assembly"] = Path.GetFileName(candidate.Path);
            await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString(JsonOptions), token);
        }
        if (!SafeId(id ?? "")) throw new InvalidDataException("Invalid plugin id.");
        return new PluginReleaseEntry(id!, name ?? id!, description ?? "", runtime!, version ?? "unknown",
            id + ".zip", "", 0);
    }

    private static string? ReadString(JsonElement root, string key)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static (string Id, string Version)? ReadAssemblyIdentity(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return null; // 原生依赖不是插件入口。
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly) return null;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var handle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(handle);
                if ((type.Attributes & TypeAttributes.Abstract) != 0) continue;
                foreach (var attributeHandle in type.GetCustomAttributes())
                {
                    if (ReadAttribute(metadata, attributeHandle, "PlatformAdapterAttribute") is not { } blob) continue;
                    var id = blob.ReadSerializedString();
                    var fields = ReadProperties(blob);
                    if (fields.TryGetValue("PluginKey", out var pluginKey)) id = pluginKey;
                    if (!SafeId(id ?? "")) throw new InvalidDataException("Assembly contains an invalid PluginKey.");
                    ids.Add(id!);
                }
            }
            if (ids.Count == 0) return null;
            if (ids.Count != 1) throw new InvalidDataException("All platforms in a package must use the same PluginKey.");
            var assembly = metadata.GetAssemblyDefinition();
            foreach (var handle in assembly.GetCustomAttributes())
            {
                if (ReadAttribute(metadata, handle, "PluginContractAttribute") is not { } blob) continue;
                var fields = ReadProperties(blob);
                DotNetPackageLoader.ValidateContractRange(fields.GetValueOrDefault("MinVersion"), fields.GetValueOrDefault("MaxVersion"));
            }
            return (ids.Single(), assembly.Version.ToString());
        }
        catch (BadImageFormatException) { return null; }
    }

    private static BlobReader? ReadAttribute(MetadataReader metadata, CustomAttributeHandle handle, string name)
    {
        var attribute = metadata.GetCustomAttribute(handle);
        if (attribute.Constructor.Kind != HandleKind.MemberReference) return null;
        var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (constructor.Parent.Kind != HandleKind.TypeReference) return null;
        var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
        if (!metadata.StringComparer.Equals(type.Namespace, "Router.Contracts.Plugins") || !metadata.StringComparer.Equals(type.Name, name)
            || type.ResolutionScope.Kind != HandleKind.AssemblyReference
            || !metadata.StringComparer.Equals(metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name, "Router.Contracts")) return null;
        var blob = metadata.GetBlobReader(attribute.Value);
        if (blob.ReadUInt16() != 1) throw new InvalidDataException("Invalid plugin attribute.");
        return blob;
    }

    private static Dictionary<string, string?> ReadProperties(BlobReader blob)
    {
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        var count = blob.ReadUInt16();
        for (var index = 0; index < count; index++)
        {
            if (blob.ReadByte() is not (0x53 or 0x54) || blob.ReadByte() != 0x0e)
                throw new InvalidDataException("Unsupported plugin attribute field.");
            var name = blob.ReadSerializedString() ?? throw new InvalidDataException("Missing plugin attribute field name.");
            fields.Add(name, blob.ReadSerializedString());
        }
        return fields;
    }
}
