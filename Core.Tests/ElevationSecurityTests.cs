using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Rootout.Core.Cleanup;
using Rootout.Core.Uninstall;
using Xunit;

namespace Rootout.Core.Tests;

/// <summary>Testlerde junction oluşturma (mklink /J yönetici yetkisi gerektirmez).</summary>
internal static class Junction
{
    public static void Create(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(link);
        psi.ArgumentList.Add(target);
        using var p = Process.Start(psi)!;
        p.WaitForExit(15000);
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "junction oluşturulamadı");
    }

    /// <summary>Junction'ın kendisini siler (hedefe dokunmaz).</summary>
    public static void Remove(string link)
    {
        try
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link, recursive: false);
            }
        }
        catch
        {
        }
    }
}

public sealed class ElevationSecurityTests : IDisposable
{
    private const string Uninstall = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Orbit";
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_ElevSec_{Guid.NewGuid():N}");
    private readonly List<string> _junctions = [];

    public ElevationSecurityTests()
    {
        Directory.CreateDirectory(_sandbox);
    }

    private string JobsDir => Path.Combine(_sandbox, "user", "Rootout", "jobs");

    private ProtectedStore Store => new(Path.Combine(_sandbox, "PD", "Rootout"));

    public void Dispose()
    {
        foreach (var j in _junctions)
        {
            Junction.Remove(j);
        }

        try
        {
            Directory.Delete(_sandbox, recursive: true);
        }
        catch
        {
        }
    }

    private void MakeJunction(string link, string target)
    {
        Junction.Create(link, target);
        _junctions.Add(link);
    }

    private static ElevatedDeleteJob SampleJob(DateTime? created = null) => new(
        "Orbit",
        BackupMode.Always,
        [new LeftoverCandidate(LeftoverKind.RegistryKey, Uninstall, 0, LeftoverRisk.Safe, Location: LeftoverLocation.UninstallEntry)],
        CreatedAtUtc: created ?? DateTime.UtcNow);

    [Fact]
    public void Job_RoundTrips_WithMatchingHash()
    {
        var (path, hash) = ElevationService.WriteJob(SampleJob(), JobsDir);

        var job = ElevationService.ReadVerifiedJob(path, hash, out var error);

        Assert.Equal(string.Empty, error);
        Assert.NotNull(job);
        Assert.Single(job.Items);
        Assert.Equal(ElevatedJobKind.DeleteLeftovers, job.Kind);
    }

    [Fact]
    public void Job_TamperedAfterWrite_IsRejected()
    {
        var (path, hash) = ElevationService.WriteJob(SampleJob(), JobsDir);
        var text = File.ReadAllText(path).Replace("Orbit", "Windows");
        File.WriteAllText(path, text);

        Assert.Null(ElevationService.ReadVerifiedJob(path, hash, out var error));
        Assert.Equal("JobHashMismatch", error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public void Job_WithMissingOrWrongHash_IsRejected(string hash)
    {
        var (path, _) = ElevationService.WriteJob(SampleJob(), JobsDir);

        Assert.Null(ElevationService.ReadVerifiedJob(path, hash, out var error));
        Assert.NotEqual(string.Empty, error);
    }

    [Fact]
    public void Job_Expired_IsRejected()
    {
        var (path, hash) = ElevationService.WriteJob(SampleJob(DateTime.UtcNow.AddMinutes(-20)), JobsDir);
        Assert.Null(ElevationService.ReadVerifiedJob(path, hash, out var error));
        Assert.Equal("JobExpired", error);

        var (future, futureHash) = ElevationService.WriteJob(SampleJob(DateTime.UtcNow.AddHours(1)), JobsDir);
        Assert.Null(ElevationService.ReadVerifiedJob(future, futureHash, out error));
        Assert.Equal("JobExpired", error);
    }

    [Fact]
    public void JobPath_MustBeInRootoutJobsFolder_WithExpectedName()
    {
        var (good, _) = ElevationService.WriteJob(SampleJob(), JobsDir);
        Assert.True(ElevationService.IsValidJobPath(good));

        var wrongFolder = Path.Combine(_sandbox, "user", "Other", "jobs", Path.GetFileName(good));
        Directory.CreateDirectory(Path.GetDirectoryName(wrongFolder)!);
        File.Copy(good, wrongFolder);
        Assert.False(ElevationService.IsValidJobPath(wrongFolder));

        var wrongName = Path.Combine(JobsDir, "evil.json");
        File.Copy(good, wrongName);
        Assert.False(ElevationService.IsValidJobPath(wrongName));

        Assert.False(ElevationService.IsValidJobPath(@"Rootout\jobs\20261213_181500_0123456789abcdef0123456789abcdef.json"));
        Assert.False(ElevationService.IsValidJobPath(Path.Combine(JobsDir, "..", "jobs", Path.GetFileName(good))));
        Assert.False(ElevationService.IsValidJobPath(Path.Combine(JobsDir, "20261213_181500_0123456789abcdef0123456789abcdef.json")));
    }

    [Fact]
    public void JobPath_ThroughJunction_IsRejected()
    {
        var (good, hash) = ElevationService.WriteJob(SampleJob(), JobsDir);
        var link = Path.Combine(_sandbox, "link");
        MakeJunction(link, Path.Combine(_sandbox, "user"));
        var viaJunction = Path.Combine(link, "Rootout", "jobs", Path.GetFileName(good));

        Assert.True(File.Exists(viaJunction));
        Assert.False(ElevationService.IsValidJobPath(viaJunction));
        Assert.Null(ElevationService.ReadVerifiedJob(viaJunction, hash, out var error));
        Assert.Equal("InvalidJobPath", error);
    }

    [Fact]
    public void Execute_ProcessesOnlyElevationItems_AndNeverHkcu()
    {
        var pd = Path.Combine(_sandbox, "ProgramData");
        var target = Path.Combine(pd, "OrbitData");
        var outside = Path.Combine(_sandbox, "Elsewhere", "OrbitData");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(target, "a.txt"), "a");
        File.WriteAllText(Path.Combine(outside, "b.txt"), "b");

        const string hkcu = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Orbit";
        var reg = new FakeRegistryBackupOperations();
        reg.ExistingKeys.Add(Uninstall);
        reg.ExistingKeys.Add(hkcu);
        reg.ExistingKeys.Add(@"HKCU\Software\OrbitSoft");

        var job = new ElevatedDeleteJob("Orbit", BackupMode.Always,
        [
            new LeftoverCandidate(LeftoverKind.Folder, target, 1, LeftoverRisk.Safe, Location: LeftoverLocation.ProgramData),
            new LeftoverCandidate(LeftoverKind.Folder, outside, 1, LeftoverRisk.Safe, Location: LeftoverLocation.ProgramData),
            new LeftoverCandidate(LeftoverKind.RegistryKey, Uninstall, 0, LeftoverRisk.Safe, Location: LeftoverLocation.UninstallEntry),
            new LeftoverCandidate(LeftoverKind.RegistryKey, hkcu, 0, LeftoverRisk.Safe, Location: LeftoverLocation.UninstallEntry),
            new LeftoverCandidate(LeftoverKind.RegistryKey, @"HKCU\Software\OrbitSoft", 0, LeftoverRisk.Safe),
            new LeftoverCandidate(LeftoverKind.Folder, Path.Combine(_sandbox, "AppData", "OrbitData"), 0, LeftoverRisk.Safe)
        ]);

        var guard = new LeftoverSafetyGuard([new LeftoverRoot(pd, LeftoverLocation.ProgramData)]) { StrictReparseChecks = true };
        var outcome = ElevationService.Execute(job, guard, Store, reg, NullCleanupLogger.Instance, machineWideRoots: [pd]);

        Assert.NotNull(outcome.Result);
        Assert.Equal(2, outcome.Result.DeletedCount);
        Assert.False(Directory.Exists(target));
        Assert.True(Directory.Exists(outside));
        Assert.DoesNotContain(Uninstall, reg.ExistingKeys);
        Assert.Contains(hkcu, reg.ExistingKeys);
        Assert.Contains(@"HKCU\Software\OrbitSoft", reg.ExistingKeys);

        // Yedek kullanıcı klasörüne değil korumalı depoya yazılır.
        Assert.StartsWith(Store.BackupDirectory, outcome.Result.BackupFolderPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, outcome.Result.SkippedCount);
    }

    [Fact]
    public void Execute_StrictMode_RefusesJunctionAboveRoot()
    {
        var real = Path.Combine(_sandbox, "real");
        var victim = Path.Combine(real, "ProgramData", "OrbitData");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "keep.txt"), "keep");
        var link = Path.Combine(_sandbox, "swapped");
        MakeJunction(link, real);
        var viaLink = Path.Combine(link, "ProgramData");

        var job = new ElevatedDeleteJob("Orbit", BackupMode.Always,
            [new LeftoverCandidate(LeftoverKind.Folder, Path.Combine(viaLink, "OrbitData"), 1, LeftoverRisk.Safe, Location: LeftoverLocation.ProgramData)]);
        var guard = new LeftoverSafetyGuard([new LeftoverRoot(viaLink, LeftoverLocation.ProgramData)]) { StrictReparseChecks = true };

        var outcome = ElevationService.Execute(job, guard, Store, new FakeRegistryBackupOperations(), NullCleanupLogger.Instance, machineWideRoots: [viaLink]);

        Assert.Equal(0, outcome.Result!.DeletedCount);
        Assert.True(File.Exists(Path.Combine(victim, "keep.txt")));
    }

    [Fact]
    public void ExactPath_ThroughJunctionAncestor_IsNeverDeleted()
    {
        var realGames = Path.Combine(_sandbox, "RealDrive", "Oyunlar");
        var victim = Path.Combine(realGames, "Orbit Game");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "save.dat"), "save");
        var link = Path.Combine(_sandbox, "Oyunlar");
        MakeJunction(link, realGames);
        var viaLink = Path.Combine(link, "Orbit Game");

        var guard = new LeftoverSafetyGuard([new LeftoverRoot(Path.Combine(_sandbox, "AppRoot"), LeftoverLocation.UserAppData)]);
        Assert.True(guard.AllowExactPath(viaLink));
        Assert.False(guard.IsAllowedFileSystemPath(viaLink));

        var backups = new BackupService(Path.Combine(_sandbox, "bk"), guard, new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);
        var result = backups.BackupAndDelete("Orbit",
            [new LeftoverCandidate(LeftoverKind.Folder, viaLink, 4, LeftoverRisk.Safe, Location: LeftoverLocation.InstallFolder)]);

        Assert.Equal(0, result.DeletedCount);
        Assert.True(File.Exists(Path.Combine(victim, "save.dat")));
    }

    [Fact]
    public void RestoreAndDeleteBackup_RequireTrustedProtectedFolder()
    {
        var store = Store;
        var folder = Path.Combine(store.BackupDirectory, "20261213_180000_Orbit");
        Directory.CreateDirectory(Path.Combine(folder, "registry"));
        File.WriteAllText(Path.Combine(folder, "registry", "001_Orbit.reg"), Uninstall);
        File.WriteAllText(Path.Combine(folder, "manifest.json"),
            $$"""{"ProgramName":"Orbit","CreatedAtUtc":"2026-12-13T18:00:00Z","Items":[{"OriginalPath":"{{Uninstall.Replace("\\", "\\\\")}}","BackupRelativePath":"registry\\001_Orbit.reg","Kind":2,"SizeBytes":0}]}""");

        var reg = new FakeRegistryBackupOperations();
        var guard = new LeftoverSafetyGuard([Path.Combine(_sandbox, "AppRoot")]);

        var untrusted = ElevationService.Execute(
            new ElevatedDeleteJob("Orbit", BackupMode.Always, [], ElevatedJobKind.RestoreBackup, folder),
            guard, store, reg, NullCleanupLogger.Instance, isTrustedOwner: _ => false);
        Assert.Equal("UntrustedBackupFolder", untrusted.Error);
        Assert.Empty(reg.ExistingKeys);

        var userDir = Path.Combine(_sandbox, "user", "Documents");
        Directory.CreateDirectory(userDir);
        File.WriteAllText(Path.Combine(userDir, "cv.docx"), "cv");
        var outsideStore = ElevationService.Execute(
            new ElevatedDeleteJob("Orbit", BackupMode.Always, [], ElevatedJobKind.DeleteBackup, userDir),
            guard, store, reg, NullCleanupLogger.Instance, isTrustedOwner: _ => true);
        Assert.Equal("UntrustedBackupFolder", outsideStore.Error);
        Assert.True(File.Exists(Path.Combine(userDir, "cv.docx")));

        var traversal = ElevationService.Execute(
            new ElevatedDeleteJob("Orbit", BackupMode.Always, [], ElevatedJobKind.DeleteBackup, Path.Combine(store.BackupDirectory, "..", "..", "..", "user", "Documents")),
            guard, store, reg, NullCleanupLogger.Instance, isTrustedOwner: _ => true);
        Assert.Equal("UntrustedBackupFolder", traversal.Error);
        Assert.True(File.Exists(Path.Combine(userDir, "cv.docx")));

        var restored = ElevationService.Execute(
            new ElevatedDeleteJob("Orbit", BackupMode.Always, [], ElevatedJobKind.RestoreBackup, folder),
            guard, store, reg, NullCleanupLogger.Instance, isTrustedOwner: _ => true);
        Assert.Equal(1, restored.Restore!.RestoredCount);
        Assert.Contains(Uninstall, reg.ExistingKeys);

        var deleted = ElevationService.Execute(
            new ElevatedDeleteJob("Orbit", BackupMode.Always, [], ElevatedJobKind.DeleteBackup, folder),
            guard, store, reg, NullCleanupLogger.Instance, isTrustedOwner: _ => true);
        Assert.True(deleted.BackupDeleted);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void ListBackups_ShowsOnlyTrustedProtectedBackups()
    {
        var store = Store;
        foreach (var name in new[] { "20261213_180000_Trusted", "20261213_180001_Planted" })
        {
            var dir = Path.Combine(store.BackupDirectory, name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"), """{"ProgramName":"Orbit","CreatedAtUtc":"2026-12-13T18:00:00Z","Items":[]}""");
        }

        var service = new BackupService(Path.Combine(_sandbox, "userbk"), new LeftoverSafetyGuard([_sandbox]), new FakeRegistryBackupOperations(),
            NullCleanupLogger.Instance, protectedStore: store, isTrustedProtectedBackup: p => p.EndsWith("Trusted"));

        var list = service.ListBackups();

        var entry = Assert.Single(list);
        Assert.True(entry.IsProtected);
        Assert.EndsWith("Trusted", entry.FolderPath);
    }

    [Fact]
    public void ProtectedStore_Security_IsLockedDown()
    {
        var security = ProtectedStore.BuildSecurity();
        Assert.True(security.AreAccessRulesProtected);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var authenticated = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        const FileSystemRights writeRights = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                                             FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
                                             FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.AppendData;

        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (sid.Equals(users) || sid.Equals(authenticated) || sid.Equals(everyone))
            {
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                Assert.Equal((FileSystemRights)0, rule.FileSystemRights & writeRights);
            }
        }

        Assert.Equal(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            security.GetOwner(typeof(SecurityIdentifier)));
    }

    [Fact]
    public void ProtectedStore_RefusesJunctionRoot()
    {
        var real = Path.Combine(_sandbox, "realstore");
        Directory.CreateDirectory(real);
        var link = Path.Combine(_sandbox, "PD2");
        MakeJunction(link, real);

        var store = new ProtectedStore(Path.Combine(link, "Rootout"));
        Assert.False(store.TryEnsureSecured(includeOwner: false));
        Assert.False(Directory.Exists(Path.Combine(real, "Rootout")));
    }

    [Fact]
    public void ProtectedStore_AppliesProtectedAcl()
    {
        var store = new ProtectedStore(Path.Combine(_sandbox, "PD3", "Rootout"));
        Directory.CreateDirectory(store.BackupDirectory);
        Directory.CreateDirectory(store.ResultsDirectory);
        Directory.CreateDirectory(store.LogsDirectory);
        try
        {
            Assert.True(store.TryEnsureSecured(includeOwner: false));
            var acl = new DirectoryInfo(store.BackupDirectory).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
        }
        finally
        {
            // Temizlik için izinleri geri aç (sahip olduğumuz klasörler).
            var me = WindowsIdentity.GetCurrent().User!;
            foreach (var dir in new[] { store.BackupDirectory, store.ResultsDirectory, store.LogsDirectory, store.RootDirectory })
            {
                try
                {
                    var open = new DirectorySecurity();
                    open.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                    new DirectoryInfo(dir).SetAccessControl(open);
                }
                catch
                {
                }
            }
        }
    }

    [Fact]
    public void Confirmation_IsRequired_AndFailsClosed()
    {
        var job = SampleJob();
        Assert.False(ElevationService.IsConfirmed(job, Store, null));
        Assert.False(ElevationService.IsConfirmed(job, Store, (_, _) => throw new InvalidOperationException()));
        Assert.False(ElevationService.IsConfirmed(job, Store, (_, _) => false));

        string? shown = null;
        Assert.True(ElevationService.IsConfirmed(job, Store, (_, text) => { shown = text; return true; }));
        Assert.Contains(Uninstall, shown);
    }

    [Fact]
    public void ConfirmationText_ListsRealPaths_Truncates_AndWarnsWithoutBackup()
    {
        var items = Enumerable.Range(0, 20)
            .Select(i => new LeftoverCandidate(LeftoverKind.Folder, $@"C:\Program Files\Vendor{i:D2}", 0, LeftoverRisk.Safe, Location: LeftoverLocation.ProgramFiles))
            .ToList();
        var text = ElevationService.BuildConfirmationText(new ElevatedDeleteJob("Harmless Name", BackupMode.Off, items), Store, maxItems: 5);

        Assert.Contains(@"C:\Program Files\Vendor00", text);
        Assert.Contains(@"C:\Program Files\Vendor04", text);
        Assert.DoesNotContain(@"C:\Program Files\Vendor05", text);
        Assert.Contains("15", text);
        Assert.Contains("20", text);
        Assert.Contains(Rootout.Core.Localization.LocalizationService.Get("Elevation.ConfirmNoBackup"), text);
    }

    [Fact]
    public void ConfirmationText_ForRestore_ReadsPathsFromProtectedManifest()
    {
        var folder = Path.Combine(Store.BackupDirectory, "20261213_180000_Orbit");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "manifest.json"),
            """{"ProgramName":"Orbit","CreatedAtUtc":"2026-12-13T18:00:00Z","Items":[{"OriginalPath":"C:\\Program Files\\Orbit","BackupRelativePath":"files\\001_Orbit","Kind":0,"SizeBytes":1}]}""");

        var text = ElevationService.BuildConfirmationText(
            new ElevatedDeleteJob("Something Else", BackupMode.Always, [], ElevatedJobKind.RestoreBackup, folder), Store);

        Assert.Contains(@"C:\Program Files\Orbit", text);
        Assert.Contains(folder, text);
    }

    [Fact]
    public void ElevatedInvocation_IsDetected()
    {
        Assert.True(ElevationService.IsElevatedJobInvocation(["app.exe", ElevationService.JobArgument, "x", "y"]));
        Assert.False(ElevationService.IsElevatedJobInvocation(["app.exe"]));
    }
}
