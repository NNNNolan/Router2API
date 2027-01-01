using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Router.Host.Plugins.Magpie;

public sealed record MagpieBunStatus(string BunPath, string? ResolvedPath, string? DownloadVersion, string? Error);

internal static class MagpieBun
{
    internal const string ConfigKey = "Plugins:Magpie:BunPath";
    private const string Version = "1.4.2";
    private static readonly string Executable = OperatingSystem.IsWindows() ? "bun.exe" : "bun";

    // 与 Dockerfile 同步升级。校验值来自 Bun 官方 bun-v1.4.2/SHASUMS256.txt。
    private static readonly (string Target, string Sha256)? Release = OperatingSystem.IsWindows()
        ? RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => ("bun-windows-x64-baseline", "78c221c2376f79731ccf4e4af0b3bb46d81fefa3296c5abee09ad8a1b21e68c6"),
            Architecture.Arm64 => ("bun-windows-aarch64", "a7a16b876a305fd1029c66dbd27007b4f6112ae896532f675878731a21e50cfd"),
            _ => null
        } : null;

    private static string CachePath(string target) => Path.Combine(AppContext.BaseDirectory, "MagpieRuntime", target + "-" + Version, Executable);

    internal static string? Validate(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(path), Executable, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return $"请填写宿主本机 {Executable} 的完整路径。";
        return File.Exists(path) ? null : "找不到指定的 Bun 可执行文件。";
    }

    private static IEnumerable<string> Candidates()
    {
        if (Release is { } release) yield return CachePath(release.Target);
        yield return Path.Combine(AppContext.BaseDirectory, "MagpieRuntime", Executable);
        yield return Path.Combine(AppContext.BaseDirectory, Executable);
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = folder.Trim().Trim('"');
            if (Path.IsPathFullyQualified(directory)) yield return Path.Combine(directory, Executable);
        }
        var install = Environment.GetEnvironmentVariable("BUN_INSTALL");
        if (!string.IsNullOrWhiteSpace(install) && Path.IsPathFullyQualified(install)) yield return Path.Combine(install, "bin", Executable);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length != 0) yield return Path.Combine(profile, ".bun", "bin", Executable);
    }

    internal static MagpieBunStatus Status(IConfiguration? configuration)
    {
        var configured = configuration?[ConfigKey]?.Trim() ?? "";
        var path = configured.Length > 0 ? configured : Environment.GetEnvironmentVariable("ROUTER2API_MAGPIE_BUN")?.Trim();
        if (!string.IsNullOrWhiteSpace(path))
        {
            var error = Validate(path);
            return new(configured, error is null ? path : null, null, error);
        }
        var found = Candidates().FirstOrDefault(File.Exists);
        if (found is not null) return new(configured, found, null, null);
        return Release is null
            ? new(configured, null, null, "未找到 Bun，请安装后在配置中心指定可执行文件路径。")
            : new(configured, null, Version, null);
    }

    // 调用方已持有插件重载锁。配置查询和纯页面插件不会触发下载。
    internal static async Task<string> EnsureAsync(IConfiguration? configuration, CancellationToken token)
    {
        var status = Status(configuration);
        if (status.ResolvedPath is not null) return status.ResolvedPath;
        if (Release is not { } release || status.Error is not null) throw new InvalidDataException(status.Error);
        var path = CachePath(release.Target);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3), MaxResponseContentBufferSize = 100 << 20 };
            var url = $"https://github.com/oven-sh/bun/releases/download/bun-v{Version}/{release.Target}.zip";
            var bytes = await client.GetByteArrayAsync(url, token);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != release.Sha256)
                throw new InvalidDataException($"Bun {Version} 安装包 SHA-256 校验失败。");
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var entry = archive.GetEntry(release.Target + "/" + Executable)
                ?? throw new InvalidDataException("Bun 安装包缺少可执行文件。");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var input = entry.Open())
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(output, token);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { /* 另一个宿主已发布相同版本。 */ }
            return path;
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            throw new InvalidDataException($"自动安装 Bun {Version} 失败，请检查网络和目录权限，或在配置中心指定 bun.exe。", e);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
