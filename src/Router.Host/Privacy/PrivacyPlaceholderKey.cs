using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Router.Host.Privacy;

/// <summary>宿主安装的脱敏密钥，仅在启动时读取或创建，不参与设置读写。</summary>
internal sealed class PrivacyPlaceholderKey
{
    internal const string FileName = "privacy-placeholder.key";
    private const int KeySize = 32;
    private readonly byte[] _bytes;

    private PrivacyPlaceholderKey(byte[] bytes) => _bytes = bytes;

    internal ReadOnlySpan<byte> Bytes => _bytes;

    internal static PrivacyPlaceholderKey LoadOrCreate(string configDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        Directory.CreateDirectory(configDirectory);
        var path = Path.Combine(configDirectory, FileName);
        try { return Read(path); }
        catch (FileNotFoundException) { /* 只有首次启动缺少文件时才创建。 */ }

        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var output = CreatePrivateFile(temporaryPath);
        try
        {
            using (output)
            {
                Span<byte> candidate = stackalloc byte[KeySize];
                RandomNumberGenerator.Fill(candidate);
                output.Write(candidate);
                output.Flush(flushToDisk: true);
            }
            Publish(temporaryPath, path);
            return Read(path);
        }
        finally { File.Delete(temporaryPath); }
    }

    private static PrivacyPlaceholderKey Read(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length != KeySize)
            throw new InvalidDataException($"隐私占位符密钥文件必须恰好包含 {KeySize} 字节：{path}");
        var bytes = new byte[KeySize];
        input.ReadExactly(bytes);
        return new PrivacyPlaceholderKey(bytes);
    }

    private static FileStream CreatePrivateFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var account = identity.User ?? throw new InvalidOperationException("无法确定当前 Windows 服务账号。");
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
                4096, FileOptions.None, security);
        }
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }

    private static void Publish(string source, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            try { File.Move(source, destination, overwrite: false); }
            catch (IOException error) when ((error.HResult & 0xffff) is 80 or 183) { /* 另一个宿主已发布。 */ }
            return;
        }

        // Unix 上 .NET 10 的无覆盖 Move 可能先 lstat 再 rename；link 在内核中原子检查目标不存在。
        if (Link(source, destination) == 0) return;
        var errno = Marshal.GetLastPInvokeError();
        if (errno != 17) // EEXIST：另一个宿主已发布，调用方读取胜出的文件。
            throw new IOException($"无法发布隐私占位符密钥文件 {destination}：{Marshal.GetPInvokeErrorMessage(errno)}");
    }

    // CharSet.Ansi 在 Unix 上按 UTF-8 编组文件路径。
    [DllImport("libc", EntryPoint = "link", ExactSpelling = true, SetLastError = true,
        CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Link(string source, string destination);
}
