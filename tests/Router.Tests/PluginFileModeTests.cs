using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Router.Host.Plugins;

namespace Router.Tests;

[TestClass]
public sealed class PluginFileModeTests
{
    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(0x1FF, 0x1ED)]
    [DataRow(0x1C0, 0x1C0)]
    [DataRow(0x1A4, 0x1A4)]
    [DataRow(0xFFF, 0x1ED)]
    public void NormalizeUnixFileModeStripsSpecialAndSharedWriteBits(int input, int expected)
    {
        ((int)PluginReleaseService.NormalizeUnixFileMode((UnixFileMode)input)).Should().Be(expected);
    }

    [TestMethod]
    public async Task ZipExtractionPreservesSafeExecutableMode()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "test-data", "mode-zip-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            {
                var manifest = zip.CreateEntry("upload/plugin.json");
                await using (var output = manifest.Open()) await output.WriteAsync("{}"u8.ToArray());
                var tool = zip.CreateEntry("upload/bin/tool.sh");
                await using (var output = tool.Open()) await output.WriteAsync("#!"u8.ToArray());
                tool.ExternalAttributes = 0x1FF << 16;
            }
            bytes.Position = 0;
            using var archive = new ZipArchive(bytes, ZipArchiveMode.Read);
            await PluginReleaseService.ExtractPackageAsync(archive, root, "upload/", CancellationToken.None);

            File.Exists(Path.Combine(root, "plugin.json")).Should().BeTrue();
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(Path.Combine(root, "bin", "tool.sh")).Should().Be((UnixFileMode)0x1ED);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task TarExtractionPreservesSafeExecutableMode()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "test-data", "mode-tar-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var bytes = new MemoryStream();
            using (var gzip = new GZipStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
            using (var writer = new TarWriter(gzip, leaveOpen: true))
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "package/package.json")
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes("{}"))
                });
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "package/bin/tool")
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes("#!")),
                    Mode = (UnixFileMode)0xFFF
                });
            }
            await PluginReleaseService.ExtractMagpieAsync(bytes.ToArray(), root, CancellationToken.None);

            File.Exists(Path.Combine(root, "package.json")).Should().BeTrue();
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(Path.Combine(root, "bin", "tool")).Should().Be((UnixFileMode)0x1ED);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotCopyPreservesSafeExecutableMode()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "test-data", "mode-copy-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var target = Path.Combine(root, "target");
        try
        {
            Directory.CreateDirectory(Path.Combine(source, "bin"));
            var tool = Path.Combine(source, "bin", "tool");
            await File.WriteAllTextAsync(tool, "#!");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tool, (UnixFileMode)0x1FF);

            await PluginCatalog.CopyMagpieAsync(source, target, CancellationToken.None);

            (await File.ReadAllTextAsync(Path.Combine(target, "bin", "tool"))).Should().Be("#!");
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(Path.Combine(target, "bin", "tool")).Should().Be((UnixFileMode)0x1ED);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
