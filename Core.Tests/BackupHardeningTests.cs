using System.Text;
using System.Text.Json;
using Rootout.Core.Cleanup;
using Rootout.Core.Programs;
using Rootout.Core.Uninstall;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class BackupHardeningTests : IDisposable
{
    private readonly string _sandbox;
    private readonly string _fakeAppData;
    private readonly string _fakeLocalAppData;
    private readonly string _fakeBackupRoot;

    public BackupHardeningTests()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Hardening_{Guid.NewGuid():N}");
        _fakeAppData = Path.Combine(_sandbox, "AppDataRoaming");
        _fakeLocalAppData = Path.Combine(_sandbox, "AppDataLocal");
        _fakeBackupRoot = Path.Combine(_sandbox, "Backups");

        Directory.CreateDirectory(_fakeAppData);
        Directory.CreateDirectory(_fakeLocalAppData);
        Directory.CreateDirectory(_fakeBackupRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandbox))
            {
                Directory.Delete(_sandbox, recursive: true);
            }
        }
        catch
        {
        }
    }

    private BackupService CreateService(FakeRegistryBackupOperations? reg = null)
        => new(_fakeBackupRoot, new LeftoverSafetyGuard([_fakeAppData]), reg ?? new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);

    private string WriteManifest(string folderName, params BackupManifestItem[] items)
    {
        var folder = Path.Combine(_fakeBackupRoot, folderName);
        Directory.CreateDirectory(folder);
        var manifest = new BackupManifest("TestApp", DateTime.UtcNow, items);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(manifest));
        return folder;
    }

    [Fact]
    public void BackupAndDelete_TwiceInSameSecond_CreatesSeparateBackups()
    {
        var service = CreateService();
        var first = Path.Combine(_fakeAppData, "TwinApp");
        Directory.CreateDirectory(first);
        File.WriteAllText(Path.Combine(first, "a.txt"), "1");

        var r1 = service.BackupAndDelete("TwinApp", [new LeftoverCandidate(LeftoverKind.Folder, first, 1, LeftoverRisk.Safe)]);

        Directory.CreateDirectory(first);
        File.WriteAllText(Path.Combine(first, "b.txt"), "2");
        var r2 = service.BackupAndDelete("TwinApp", [new LeftoverCandidate(LeftoverKind.Folder, first, 1, LeftoverRisk.Safe)]);

        Assert.Equal(1, r1.DeletedCount);
        Assert.Equal(1, r2.DeletedCount);
        Assert.NotEqual(r1.BackupFolderPath, r2.BackupFolderPath);
        Assert.True(File.Exists(Path.Combine(r1.BackupFolderPath, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(r2.BackupFolderPath, "manifest.json")));
        Assert.False(File.Exists(Path.Combine(r1.BackupFolderPath, "manifest.json.tmp")));
    }

    [Fact]
    public void BackupAndDelete_NothingDeleted_LeavesNoEmptyBackupFolder()
    {
        var service = CreateService();
        var missing = Path.Combine(_fakeAppData, "GhostApp");

        var result = service.BackupAndDelete("GhostApp", [new LeftoverCandidate(LeftoverKind.Folder, missing, 0, LeftoverRisk.Safe)]);

        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(string.Empty, result.BackupFolderPath);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_fakeBackupRoot));
    }

    [Fact]
    public void Restore_RejectsManifestPathsOutsideAllowedRoots()
    {
        var outsideTarget = Path.Combine(_sandbox, "Outside", "Evil");
        var folder = WriteManifest("tampered",
            new BackupManifestItem(outsideTarget, Path.Combine("files", "001_Evil"), LeftoverKind.Folder, 1));
        Directory.CreateDirectory(Path.Combine(folder, "files", "001_Evil"));

        var result = CreateService().Restore(folder);

        Assert.Equal(0, result.RestoredCount);
        Assert.Equal(1, result.FailedCount);
        Assert.False(Directory.Exists(outsideTarget));
    }

    [Fact]
    public void Restore_RejectsBackupRelativePathEscapingBackupFolder()
    {
        var secret = Path.Combine(_sandbox, "secret.txt");
        File.WriteAllText(secret, "keep-me");
        var target = Path.Combine(_fakeAppData, "StolenApp", "secret.txt");

        var folder = WriteManifest("escape",
            new BackupManifestItem(target, Path.Combine("..", "..", "secret.txt"), LeftoverKind.File, 7));

        var result = CreateService().Restore(folder);

        Assert.Equal(0, result.RestoredCount);
        Assert.Equal(1, result.FailedCount);
        Assert.True(File.Exists(secret));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void Restore_PartialFolder_MergesOnlyMissingFilesWithoutOverwriting()
    {
        var original = Path.Combine(_fakeAppData, "HalfApp");
        Directory.CreateDirectory(Path.Combine(original, "sub"));
        File.WriteAllText(Path.Combine(original, "locked.dat"), "current-version");

        var relBackup = Path.Combine("files", "001_HalfApp");
        var folder = WriteManifest("partial",
            new BackupManifestItem(original, relBackup, LeftoverKind.Folder, 10, IsPartial: true));
        var backupDir = Path.Combine(folder, relBackup);
        Directory.CreateDirectory(Path.Combine(backupDir, "sub"));
        File.WriteAllText(Path.Combine(backupDir, "locked.dat"), "backup-version");
        File.WriteAllText(Path.Combine(backupDir, "deleted.txt"), "was-deleted");
        File.WriteAllText(Path.Combine(backupDir, "sub", "inner.txt"), "inner");

        var service = CreateService();
        var result = service.Restore(folder);

        Assert.Equal(1, result.RestoredCount);
        Assert.Equal("current-version", File.ReadAllText(Path.Combine(original, "locked.dat")));
        Assert.Equal("was-deleted", File.ReadAllText(Path.Combine(original, "deleted.txt")));
        Assert.Equal("inner", File.ReadAllText(Path.Combine(original, "sub", "inner.txt")));

        // İkinci kez: eksik dosya kalmadığı için çakışma sayılır.
        var second = service.Restore(folder);
        Assert.Equal(0, second.RestoredCount);
        Assert.Equal(1, second.SkippedConflictCount);
    }

    [Fact]
    public void RegFileOnlyTouchesKey_AcceptsOwnKeyAndChildren_RejectsOthers()
    {
        var good = Path.Combine(_sandbox, "good.reg");
        File.WriteAllText(good,
            "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\OrbitEditor]\r\n\"Theme\"=\"Dark\"\r\n\r\n[HKEY_CURRENT_USER\\Software\\OrbitEditor\\Recent]\r\n",
            Encoding.Unicode);
        Assert.True(BackupService.RegFileOnlyTouchesKey(good, @"HKCU\Software\OrbitEditor"));

        var bad = Path.Combine(_sandbox, "bad.reg");
        File.WriteAllText(bad,
            "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\OrbitEditor]\r\n\r\n[HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Run]\r\n\"x\"=\"evil.exe\"\r\n",
            Encoding.Unicode);
        Assert.False(BackupService.RegFileOnlyTouchesKey(bad, @"HKCU\Software\OrbitEditor"));

        var prefixTrick = Path.Combine(_sandbox, "prefix.reg");
        File.WriteAllText(prefixTrick, "[HKEY_CURRENT_USER\\Software\\OrbitEditorEvil]\r\n", Encoding.Unicode);
        Assert.False(BackupService.RegFileOnlyTouchesKey(prefixTrick, @"HKCU\Software\OrbitEditor"));

        var deleteOther = Path.Combine(_sandbox, "delete.reg");
        File.WriteAllText(deleteOther, "[-HKEY_CURRENT_USER\\Software\\Other]\r\n", Encoding.Unicode);
        Assert.False(BackupService.RegFileOnlyTouchesKey(deleteOther, @"HKCU\Software\OrbitEditor"));
    }

    [Fact]
    public void LeftoverScanner_SharedVersionFolder_IsNotMarkedSafe()
    {
        var programsRoot = Path.Combine(_fakeLocalAppData, "Programs");
        var pythonRoot = Path.Combine(programsRoot, "Python");
        var py311 = Path.Combine(pythonRoot, "Python311");
        var py312 = Path.Combine(pythonRoot, "Python312");
        Directory.CreateDirectory(py311);
        Directory.CreateDirectory(py312);

        var scanner = new LeftoverScanner(new FakeRegistryReader(), [programsRoot], NullCleanupLogger.Instance);
        var program = new InstalledProgram("Python 3.11.5 (64-bit)", "Python Software Foundation", "3.11.5", null, null, py311, "", "", "");

        // Diğer sürümün kurulum yeri bilinmese bile: kendi klasörünün yanında kardeş klasör var.
        var withoutOthers = scanner.Scan(program);
        Assert.Contains(withoutOthers, r => r.FullPath == pythonRoot && r.Risk == LeftoverRisk.Uncertain);

        // Diğer sürüm yüklü olarak bildirildiğinde de "Emin değilim".
        var other = new InstalledProgram("Python 3.12.1 (64-bit)", "Python Software Foundation", "3.12.1", null, null, py312, "", "", "");
        var withOthers = scanner.Scan(program, [other]);
        Assert.Contains(withOthers, r => r.FullPath == pythonRoot && r.Risk == LeftoverRisk.Uncertain);
    }

    [Fact]
    public void LeftoverScanner_FolderContainingAnotherInstalledProgram_IsUncertain()
    {
        var shared = Path.Combine(_fakeAppData, "PhotoSuite");
        Directory.CreateDirectory(Path.Combine(shared, "Viewer"));

        var scanner = new LeftoverScanner(new FakeRegistryReader(), [_fakeAppData], NullCleanupLogger.Instance);
        var program = new InstalledProgram("PhotoSuite", "Pix", "1.0", null, null, "", "", "", "");
        var stillInstalled = new InstalledProgram("PhotoSuite Viewer", "Pix", "1.0", null, null, "",
            "\"" + Path.Combine(shared, "Viewer", "viewer.exe") + "\",0", "", "");

        var results = scanner.Scan(program, [stillInstalled]);
        Assert.Contains(results, r => r.FullPath == shared && r.Risk == LeftoverRisk.Uncertain);
    }

    [Fact]
    public void LeftoverScanner_OwnFolderWithoutSiblings_StaysSafe()
    {
        var programsRoot = Path.Combine(_fakeLocalAppData, "Programs");
        var appRoot = Path.Combine(programsRoot, "SoloTool");
        var installDir = Path.Combine(appRoot, "app");
        Directory.CreateDirectory(installDir);

        var scanner = new LeftoverScanner(new FakeRegistryReader(), [programsRoot], NullCleanupLogger.Instance);
        var program = new InstalledProgram("SoloTool", "Solo", "1.0", null, null, installDir, "", "", "");

        var results = scanner.Scan(program, []);
        Assert.Contains(results, r => r.FullPath == appRoot && r.Risk == LeftoverRisk.Safe);
    }
}
