using Rootout.Core.Cleanup;
using Rootout.Core.Uninstall;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class BackupPolicyTests : IDisposable
{
    private const long Mb = 1024L * 1024;
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Policy_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_sandbox, recursive: true);
        }
        catch
        {
        }
    }

    private static LeftoverCandidate Folder(string path, long size, LeftoverLocation location) =>
        new(LeftoverKind.Folder, path, size, LeftoverRisk.Safe, Location: location);

    [Fact]
    public void Smart_BacksUpRegistryConfigsAndSaves_SkipsGameLibrariesCachesAndHugeFolders()
    {
        var reg = new LeftoverCandidate(LeftoverKind.RegistryKey, @"HKCU\Software\Orbit", 0, LeftoverRisk.Safe, Location: LeftoverLocation.Registry);
        Assert.True(BackupPolicy.ShouldBackup(reg, BackupMode.Smart));

        Assert.True(BackupPolicy.ShouldBackup(Folder(@"C:\Users\u\AppData\Roaming\Orbit", 5 * Mb, LeftoverLocation.UserAppData), BackupMode.Smart));
        Assert.True(BackupPolicy.ShouldBackup(Folder(@"C:\Users\u\Documents\My Games\Orbit", 300 * Mb, LeftoverLocation.Documents), BackupMode.Smart));

        Assert.False(BackupPolicy.ShouldBackup(Folder(@"D:\SteamLibrary\steamapps\common\Orbit", 40_000 * Mb, LeftoverLocation.GameLibrary), BackupMode.Smart));
        Assert.False(BackupPolicy.ShouldBackup(Folder(@"C:\Users\u\AppData\Local\Orbit\Cache", 2 * Mb, LeftoverLocation.UserAppData), BackupMode.Smart));
        Assert.False(BackupPolicy.ShouldBackup(Folder(@"C:\Users\u\AppData\Local\Orbit", 900 * Mb, LeftoverLocation.UserAppData), BackupMode.Smart));
    }

    [Fact]
    public void AlwaysAndOff_IgnoreRules()
    {
        var game = Folder(@"D:\SteamLibrary\steamapps\common\Orbit", 40_000 * Mb, LeftoverLocation.GameLibrary);
        var reg = new LeftoverCandidate(LeftoverKind.RegistryKey, @"HKCU\Software\Orbit", 0, LeftoverRisk.Safe);
        Assert.True(BackupPolicy.ShouldBackup(game, BackupMode.Always));
        Assert.False(BackupPolicy.ShouldBackup(reg, BackupMode.Off));
    }

    [Fact]
    public void BackupAndDelete_OffMode_DeletesWithoutCreatingBackup_AndStillRespectsGuard()
    {
        var allowedRoot = Path.Combine(_sandbox, "AppData");
        var backupRoot = Path.Combine(_sandbox, "backup");
        var target = Path.Combine(allowedRoot, "OrbitCache");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.bin"), "data");

        var outside = Path.Combine(_sandbox, "Outside", "Keep");
        Directory.CreateDirectory(outside);

        var guard = new LeftoverSafetyGuard([allowedRoot]);
        var service = new BackupService(backupRoot, guard, new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);

        var result = service.BackupAndDelete(
            "Orbit",
            [Folder(target, 4, LeftoverLocation.UserAppData), Folder(outside, 0, LeftoverLocation.UserAppData)],
            backupMode: BackupMode.Off);

        Assert.False(Directory.Exists(target));
        Assert.True(Directory.Exists(outside));
        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(1, result.DeletedWithoutBackupCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(string.Empty, result.BackupFolderPath);
        Assert.False(Directory.Exists(backupRoot) && Directory.EnumerateFileSystemEntries(backupRoot).Any());
    }
}
