using System.Diagnostics;
using FluentAssertions;
using Router.Host.Plugins.Magpie;

namespace Router.Tests;

[TestClass]
public sealed class PluginProcessLifetimeTests
{
    [TestMethod]
    [DoNotParallelize]
    public async Task WindowsJobKillsProcessTreeWhenClosed()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows job objects are Windows-only.");

        var temporary = Directory.CreateTempSubdirectory("router2api-process-job-");
        ProcessJob? job = null;
        Process? parent = null;
        Process? child = null;
        try
        {
            var script = Path.Combine(temporary.FullName, "spawn-tree.ps1");
            var marker = Path.Combine(temporary.FullName, "child.pid");
            await File.WriteAllTextAsync(script, """
                param([string]$Marker)
                Start-Sleep -Milliseconds 500
                $info = New-Object System.Diagnostics.ProcessStartInfo
                $info.FileName = $env:ComSpec
                $info.Arguments = '/d /c ping -n 60 127.0.0.1 > nul'
                $info.UseShellExecute = $false
                $info.CreateNoWindow = $true
                $child = [System.Diagnostics.Process]::Start($info)
                [IO.File]::WriteAllText($Marker, [string]$child.Id)
                while ($true) { Start-Sleep -Seconds 1 }
                """);

            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var start = new ProcessStartInfo(powershell)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(marker);

            job = ProcessJob.Create();
            parent = Process.Start(start);
            parent.Should().NotBeNull();
            job.Assign(parent!);
            var childId = await ReadPidAsync(marker, TimeSpan.FromSeconds(10));
            child = Process.GetProcessById(childId);
            child.HasExited.Should().BeFalse();

            job.Dispose();
            job = null;

            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await parent!.WaitForExitAsync(wait.Token);
            await child.WaitForExitAsync(wait.Token);
            parent.HasExited.Should().BeTrue();
            child.HasExited.Should().BeTrue();
        }
        finally
        {
            job?.Dispose();
            TryKill(parent);
            TryKill(child);
            parent?.Dispose();
            child?.Dispose();
            temporary.Delete(recursive: true);
        }
    }

    private static async Task<int> ReadPidAsync(string path, TimeSpan timeout)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed < timeout)
        {
            try
            {
                if (File.Exists(path) && int.TryParse((await File.ReadAllTextAsync(path)).Trim(), out var pid))
                    return pid;
            }
            catch (IOException)
            {
            }
            await Task.Delay(50);
        }
        Assert.Fail("Timed out waiting for the child process ID.");
        return 0;
    }

    private static void TryKill(Process? process)
    {
        try
        {
            if (process is { HasExited: false }) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
