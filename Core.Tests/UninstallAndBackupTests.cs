using System.Diagnostics;
using System.Text.Json;
using Rootout.Core.Cleanup;
using Rootout.Core.Programs;
using Rootout.Core.Uninstall;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class FakeRegistryBackupOperations : IRegistryBackupOperations
{
    public HashSet<string> ExistingKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool FailExport { get; set; }

    public bool KeyExists(string fullHkcuKeyPath) => ExistingKeys.Contains(fullHkcuKeyPath);

    public bool ExportKey(string fullHkcuKeyPath, string regFilePath)
    {
        if (FailExport || !ExistingKeys.Contains(fullHkcuKeyPath))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(regFilePath)!);
        File.WriteAllText(regFilePath, fullHkcuKeyPath);
        return true;
    }

    public bool DeleteKey(string fullHkcuKeyPath)
    {
        return ExistingKeys.Remove(fullHkcuKeyPath);
    }

    public bool ImportKey(string regFilePath)
    {
        if (!File.Exists(regFilePath))
        {
            return false;
        }

        var keyPath = File.ReadAllText(regFilePath).Trim();
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            return false;
        }

        ExistingKeys.Add(keyPath);
        return true;
    }
}

public sealed class UninstallAndBackupTests : IDisposable
{
    private readonly string _sandbox;
    private readonly string _fakeAppData;
    private readonly string _fakeLocalAppData;
    private readonly string _fakeBackupRoot;

    public UninstallAndBackupTests()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Faz4_{Guid.NewGuid():N}");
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

    [Fact]
    public void UninstallCommandParser_ParsesQuotedUnquotedAndMsiCommands()
    {
        var quoted = UninstallCommandParser.Parse("\"C:\\Program Files\\MyApp\\unins000.exe\" /VERYSILENT");
        Assert.NotNull(quoted);
        Assert.Equal(@"C:\Program Files\MyApp\unins000.exe", quoted.FileName);
        Assert.Equal("/VERYSILENT", quoted.Arguments);
        Assert.False(quoted.IsMsi);

        var unquotedWithSpaces = UninstallCommandParser.Parse(@"C:\Program Files\MyApp\uninstall.exe --remove");
        Assert.NotNull(unquotedWithSpaces);
        Assert.Equal(@"C:\Program Files\MyApp\uninstall.exe", unquotedWithSpaces.FileName);
        Assert.Equal("--remove", unquotedWithSpaces.Arguments);

        var msiInstallFlag = UninstallCommandParser.Parse("MsiExec.exe /I{0158093D-F809-455B-9429-6D16A4B5D118}");
        Assert.NotNull(msiInstallFlag);
        Assert.Equal("MsiExec.exe", msiInstallFlag.FileName);
        Assert.Equal("/X{0158093D-F809-455B-9429-6D16A4B5D118}", msiInstallFlag.Arguments);
        Assert.True(msiInstallFlag.IsMsi);

        var msiUninstallFlag = UninstallCommandParser.Parse("MsiExec.exe /X{010792BA-551A-3AC0-A7EF-0FAB4156C382}");
        Assert.NotNull(msiUninstallFlag);
        Assert.Equal("/X{010792BA-551A-3AC0-A7EF-0FAB4156C382}", msiUninstallFlag.Arguments);

        Assert.Null(UninstallCommandParser.Parse("   "));
    }

    [Fact]
    public void LeftoverScanner_ClassifiesExactAsSafe_PartialAsUncertain_UnrelatedExcluded()
    {
        var exactDir = Path.Combine(_fakeAppData, "SuperNote");
        var partialDir = Path.Combine(_fakeLocalAppData, "SuperNoteCacheHelper");
        var unrelatedDir = Path.Combine(_fakeAppData, "TotallyOtherApp");

        Directory.CreateDirectory(exactDir);
        Directory.CreateDirectory(partialDir);
        Directory.CreateDirectory(unrelatedDir);
        File.WriteAllBytes(Path.Combine(exactDir, "cfg.json"), new byte[1200]);

        var reg = new FakeRegistryReader();
        reg.SetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, @"Software\SuperNote", "Theme", "Dark");
        reg.SetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, @"Software\SuperNotePlugins", "Enabled", 1);
        reg.SetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, @"Software\OtherVendor", "Key", "Val");

        var scanner = new LeftoverScanner(reg, [_fakeAppData, _fakeLocalAppData], NullCleanupLogger.Instance);
        var program = new InstalledProgram("SuperNote 2.4 (64-bit)", "NoteLabs", "2.4", null, null, "", "", "", "");

        var results = scanner.Scan(program);

        Assert.Contains(results, r => r.Kind == LeftoverKind.Folder && r.FullPath == exactDir && r.Risk == LeftoverRisk.Safe && r.SizeBytes == 1200);
        Assert.Contains(results, r => r.Kind == LeftoverKind.Folder && r.FullPath == partialDir && r.Risk == LeftoverRisk.Uncertain);
        Assert.Contains(results, r => r.Kind == LeftoverKind.RegistryKey && r.FullPath == @"HKCU\Software\SuperNote" && r.Risk == LeftoverRisk.Safe);
        Assert.Contains(results, r => r.Kind == LeftoverKind.RegistryKey && r.FullPath == @"HKCU\Software\SuperNotePlugins" && r.Risk == LeftoverRisk.Uncertain);
        Assert.DoesNotContain(results, r => r.FullPath == unrelatedDir);
        Assert.DoesNotContain(results, r => r.FullPath.Contains("OtherVendor", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LeftoverScanner_PublisherFolderRule_NeverTargetsSharedPublisherRoot()
    {
        var publisherDir = Path.Combine(_fakeAppData, "MegaCorp");
        var targetProductDir = Path.Combine(publisherDir, "PixelDraw");
        var siblingProductDir = Path.Combine(publisherDir, "AudioMix");

        Directory.CreateDirectory(targetProductDir);
        Directory.CreateDirectory(siblingProductDir);

        var scanner = new LeftoverScanner(new FakeRegistryReader(), [_fakeAppData], NullCleanupLogger.Instance);
        var program = new InstalledProgram("PixelDraw", "MegaCorp", "1.0", null, null, "", "", "", "");

        var results = scanner.Scan(program);

        Assert.Single(results);
        Assert.Equal(targetProductDir, results[0].FullPath);
        Assert.Equal(LeftoverRisk.Safe, results[0].Risk);
        Assert.DoesNotContain(results, r => string.Equals(r.FullPath, publisherDir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SafetyGuardAndBackupService_RejectAllBlacklistedPathsAndKeys()
    {
        var guard = new LeftoverSafetyGuard([_fakeAppData, _fakeLocalAppData]);
        var fakeRegBackup = new FakeRegistryBackupOperations();
        fakeRegBackup.ExistingKeys.Add(@"HKCU\Software\Microsoft\SomeApp");
        fakeRegBackup.ExistingKeys.Add(@"HKCU\Software\Classes");

        var backupService = new BackupService(_fakeBackupRoot, guard, fakeRegBackup, NullCleanupLogger.Instance);

        string[] forbiddenPaths =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            @"C:\",
            _fakeAppData,
            Path.Combine(_fakeAppData, "Microsoft"),
            Path.Combine(_fakeAppData, "OneDrive"),
            Path.Combine(_fakeAppData, "app"), // <= 3 chars
            Path.Combine(_fakeAppData, "Common"), // generic word
            Path.Combine(_fakeAppData, "..", "OutsideEscape")
        ];

        foreach (var path in forbiddenPaths)
        {
            Assert.False(guard.IsAllowedFileSystemPath(path), $"Should reject path: {path}");
        }

        string[] forbiddenKeys =
        [
            @"HKCU\Software",
            @"HKCU\Software\Microsoft",
            @"HKCU\Software\Microsoft\Windows",
            @"HKCU\Software\Classes",
            @"HKLM\SOFTWARE\MyApp",
            @"HKCU\Software\abc"
        ];

        foreach (var key in forbiddenKeys)
        {
            Assert.False(guard.IsAllowedRegistryKey(key), $"Should reject key: {key}");
        }

        // Elle BackupAndDelete'e verilse bile reddedilmeli ve silinmemeli!
        var manualCandidates = new List<LeftoverCandidate>
        {
            new(LeftoverKind.Folder, _fakeAppData, 0, LeftoverRisk.Safe),
            new(LeftoverKind.RegistryKey, @"HKCU\Software\Microsoft\SomeApp", 0, LeftoverRisk.Safe),
            new(LeftoverKind.RegistryKey, @"HKCU\Software\Classes", 0, LeftoverRisk.Safe)
        };

        var result = backupService.BackupAndDelete("EvilTest", manualCandidates);
        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(3, result.SkippedCount);
        Assert.True(Directory.Exists(_fakeAppData));
        Assert.True(fakeRegBackup.KeyExists(@"HKCU\Software\Microsoft\SomeApp"));
        Assert.True(fakeRegBackup.KeyExists(@"HKCU\Software\Classes"));
    }

    [Fact]
    public void BackupDeleteRestore_RoundTripPreservesContentAndDoesNotOverwriteConflicts()
    {
        var guard = new LeftoverSafetyGuard([_fakeAppData]);
        var fakeRegBackup = new FakeRegistryBackupOperations();
        fakeRegBackup.ExistingKeys.Add(@"HKCU\Software\OrbitEditor");

        var appFolder = Path.Combine(_fakeAppData, "OrbitEditor");
        Directory.CreateDirectory(Path.Combine(appFolder, "sub"));
        var file1 = Path.Combine(appFolder, "settings.txt");
        var file2 = Path.Combine(appFolder, "sub", "data.bin");
        File.WriteAllText(file1, "hello-orbit");
        File.WriteAllBytes(file2, [1, 2, 3, 4, 5]);

        var service = new BackupService(_fakeBackupRoot, guard, fakeRegBackup, NullCleanupLogger.Instance);
        var candidates = new List<LeftoverCandidate>
        {
            new(LeftoverKind.Folder, appFolder, 16, LeftoverRisk.Safe),
            new(LeftoverKind.RegistryKey, @"HKCU\Software\OrbitEditor", 0, LeftoverRisk.Safe)
        };

        var deleteResult = service.BackupAndDelete("OrbitEditor", candidates);
        Assert.Equal(2, deleteResult.DeletedCount);
        Assert.Equal(0, deleteResult.SkippedCount);
        Assert.False(Directory.Exists(appFolder));
        Assert.False(fakeRegBackup.KeyExists(@"HKCU\Software\OrbitEditor"));

        var manifestPath = Path.Combine(deleteResult.BackupFolderPath, "manifest.json");
        Assert.True(File.Exists(manifestPath));
        var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath));
        Assert.NotNull(manifest);
        Assert.Equal(2, manifest.Items.Count);

        // Geri yükle
        var restoreResult = service.Restore(deleteResult.BackupFolderPath);
        Assert.Equal(2, restoreResult.RestoredCount);
        Assert.Equal(0, restoreResult.SkippedConflictCount);
        Assert.Equal("hello-orbit", File.ReadAllText(file1));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, File.ReadAllBytes(file2));
        Assert.True(fakeRegBackup.KeyExists(@"HKCU\Software\OrbitEditor"));

        // Çakışma testi: orijinal yerde öğe zaten varken tekrar geri yükleme üzerine yazmamalı!
        File.WriteAllText(file1, "modified-after-restore");
        var secondRestore = service.Restore(deleteResult.BackupFolderPath);
        Assert.Equal(0, secondRestore.RestoredCount);
        Assert.Equal(2, secondRestore.SkippedConflictCount);
        Assert.Equal("modified-after-restore", File.ReadAllText(file1));
    }

    [Fact]
    public void BackupFailure_NeverDeletesOriginal()
    {
        var guard = new LeftoverSafetyGuard([_fakeAppData]);
        var fakeRegBackup = new FakeRegistryBackupOperations { FailExport = true };
        fakeRegBackup.ExistingKeys.Add(@"HKCU\Software\ProtectedApp");

        // Dosya olarak var olan bir yolu backup root olarak ver → Directory.CreateDirectory başarısız olur
        var invalidBackupRoot = Path.Combine(_sandbox, "blocker-file");
        File.WriteAllText(invalidBackupRoot, "block");

        var appFolder = Path.Combine(_fakeAppData, "ProtectedApp");
        Directory.CreateDirectory(appFolder);
        File.WriteAllText(Path.Combine(appFolder, "keep.txt"), "must-stay");

        var failingFileService = new BackupService(invalidBackupRoot, guard, fakeRegBackup, NullCleanupLogger.Instance);
        var res1 = failingFileService.BackupAndDelete("ProtectedApp",
        [
            new LeftoverCandidate(LeftoverKind.Folder, appFolder, 9, LeftoverRisk.Safe)
        ]);
        Assert.Equal(0, res1.DeletedCount);
        Assert.Equal(1, res1.SkippedCount);
        Assert.True(Directory.Exists(appFolder));

        // Kayıt dışa aktarma başarısız olursa anahtar silinmez
        var failingRegService = new BackupService(_fakeBackupRoot, guard, fakeRegBackup, NullCleanupLogger.Instance);
        var res2 = failingRegService.BackupAndDelete("ProtectedApp",
        [
            new LeftoverCandidate(LeftoverKind.RegistryKey, @"HKCU\Software\ProtectedApp", 0, LeftoverRisk.Safe)
        ]);
        Assert.Equal(0, res2.DeletedCount);
        Assert.Equal(1, res2.SkippedCount);
        Assert.True(fakeRegBackup.KeyExists(@"HKCU\Software\ProtectedApp"));
    }

    [Fact]
    public void JunctionInsideAllowedRoot_IsRejectedByScannerAndBackupService()
    {
        var outsideDir = Path.Combine(_sandbox, "OutsideSecret");
        Directory.CreateDirectory(outsideDir);
        var secretFile = Path.Combine(outsideDir, "precious.txt");
        File.WriteAllText(secretFile, "do-not-delete");

        var junctionDir = Path.Combine(_fakeAppData, "LinkedApp");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionDir}\" \"{outsideDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit();
        Assert.Equal(0, proc.ExitCode);

        var scanner = new LeftoverScanner(new FakeRegistryReader(), [_fakeAppData], NullCleanupLogger.Instance);
        var program = new InstalledProgram("LinkedApp", "Pub", "1.0", null, null, "", "", "", "");

        Assert.Empty(scanner.Scan(program));

        var service = new BackupService(_fakeBackupRoot, scanner.SafetyGuard, new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);
        var res = service.BackupAndDelete("LinkedApp", [new LeftoverCandidate(LeftoverKind.Folder, junctionDir, 10, LeftoverRisk.Safe)]);

        Assert.Equal(0, res.DeletedCount);
        Assert.Equal(1, res.SkippedCount);
        Assert.True(File.Exists(secretFile));

        Directory.Delete(junctionDir);
    }
}
