using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Router.Host.Privacy;

namespace Router.Tests;

[TestClass]
public sealed class PrivacyPlaceholderKeyTests
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("router-privacy-key-");
    private string KeyPath => Path.Combine(_directory.FullName, PrivacyPlaceholderKey.FileName);

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var file in _directory.EnumerateFiles()) file.Delete();
        _directory.Delete();
    }

    [TestMethod]
    public void NewKeyIsPrivateAndSurvivesRestart()
    {
        var created = PrivacyPlaceholderKey.LoadOrCreate(_directory.FullName);
        var reopened = PrivacyPlaceholderKey.LoadOrCreate(_directory.FullName);

        Assert.AreEqual(32, created.Bytes.Length);
        Assert.IsTrue(created.Bytes.SequenceEqual(reopened.Bytes));
        Assert.IsTrue(created.Bytes.SequenceEqual(File.ReadAllBytes(KeyPath)));
        if (OperatingSystem.IsWindows())
        {
            using var account = WindowsIdentity.GetCurrent();
            var security = new FileInfo(KeyPath).GetAccessControl();
            Assert.IsTrue(security.AreAccessRulesProtected);
            var rule = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Single();
            Assert.AreEqual(account.User, rule.IdentityReference);
            Assert.AreEqual(AccessControlType.Allow, rule.AccessControlType);
        }
        else Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyPath));
    }

    [TestMethod]
    public async Task ConcurrentFirstStartsShareOneCompleteKey()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = Enumerable.Range(0, 16).Select(async _ =>
        {
            await start.Task.ConfigureAwait(false);
            return PrivacyPlaceholderKey.LoadOrCreate(_directory.FullName);
        }).ToArray();
        start.SetResult();
        var keys = await Task.WhenAll(readers);

        var persisted = File.ReadAllBytes(KeyPath);
        Assert.AreEqual(32, persisted.Length);
        Assert.IsTrue(keys.All(key => key.Bytes.SequenceEqual(persisted)));
        Assert.AreEqual(1, _directory.EnumerateFiles().Count());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(31)]
    [DataRow(33)]
    public void InvalidExistingKeyIsRejectedWithoutReplacement(int size)
    {
        var original = RandomNumberGenerator.GetBytes(size);
        File.WriteAllBytes(KeyPath, original);

        Assert.ThrowsExactly<InvalidDataException>(() => PrivacyPlaceholderKey.LoadOrCreate(_directory.FullName));
        Assert.IsTrue(original.AsSpan().SequenceEqual(File.ReadAllBytes(KeyPath)));
        Assert.AreEqual(1, _directory.EnumerateFiles().Count());
    }
}
