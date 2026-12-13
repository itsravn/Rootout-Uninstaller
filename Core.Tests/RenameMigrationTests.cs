using System.Text.Json;
using Rootout.Core.Cleanup;
using Rootout.Core.Uninstall;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class RenameMigrationTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Migrate_{Guid.NewGuid():N}");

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

    [Fact]
    public void AppInfo_UsesNewNameForAllDataFolders()
    {
        Assert.Equal("Rootout", AppInfo.Name);
        Assert.Equal("Rootout", Path.GetFileName(AppInfo.DataDirectory));
        Assert.Equal("cbaUninstaller", Path.GetFileName(AppInfo.LegacyDataDirectory));
        Assert.StartsWith(AppInfo.DataDirectory, AppInfo.BackupDirectory);
        Assert.Equal("Rootout", Path.GetFileName(ProtectedStore.Default.RootDirectory));

        // Yönetici iş dosyası yalnızca yeni adın jobs klasöründe kabul edilir.
        var good = Path.Combine(_sandbox, "Rootout", "jobs", "20261213_181500_0123456789abcdef0123456789abcdef.json");
        var legacy = Path.Combine(_sandbox, "cbaUninstaller", "jobs", "20261213_181500_0123456789abcdef0123456789abcdef.json");
        Directory.CreateDirectory(Path.GetDirectoryName(good)!);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(good, "{}");
        File.WriteAllText(legacy, "{}");
        Assert.True(ElevationService.IsValidJobPath(good));
        Assert.False(ElevationService.IsValidJobPath(legacy));
    }

    [Fact]
    public void Migrate_MovesWholeLegacyFolder_WhenNewFolderMissing()
    {
        var legacy = Path.Combine(_sandbox, "cbaUninstaller");
        var target = Path.Combine(_sandbox, "Rootout");
        Directory.CreateDirectory(Path.Combine(legacy, "backup", "20260101_000000_App"));
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "{}");

        var result = LegacyDataMigrator.Migrate(legacy, target);

        Assert.True(result.LegacyFound);
        Assert.False(Directory.Exists(legacy));
        Assert.True(File.Exists(Path.Combine(target, "settings.json")));
        Assert.True(Directory.Exists(Path.Combine(target, "backup", "20260101_000000_App")));
    }

    [Fact]
    public void Migrate_MergesWithoutOverwriting_WhenBothExist()
    {
        var legacy = Path.Combine(_sandbox, "cbaUninstaller");
        var target = Path.Combine(_sandbox, "Rootout");
        Directory.CreateDirectory(Path.Combine(legacy, "backup", "old_backup"));
        File.WriteAllText(Path.Combine(legacy, "backup", "old_backup", "manifest.json"), "old");
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "legacy");
        File.WriteAllText(Path.Combine(legacy, "uninstall-history.json"), "[]");
        Directory.CreateDirectory(Path.Combine(target, "backup", "new_backup"));
        File.WriteAllText(Path.Combine(target, "settings.json"), "new");

        var result = LegacyDataMigrator.Migrate(legacy, target);

        Assert.True(result.LegacyFound);
        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "settings.json")));
        Assert.True(File.Exists(Path.Combine(target, "uninstall-history.json")));
        Assert.True(File.Exists(Path.Combine(target, "backup", "old_backup", "manifest.json")));
        Assert.True(Directory.Exists(Path.Combine(target, "backup", "new_backup")));
        // Üzerine yazılmayan eski settings.json eski klasörde kalır; başka bir şey kalmaz.
        Assert.True(File.Exists(Path.Combine(legacy, "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(legacy, "backup")));
    }

    [Fact]
    public void Migrate_NoLegacyFolder_DoesNothing()
    {
        var result = LegacyDataMigrator.Migrate(Path.Combine(_sandbox, "nope"), Path.Combine(_sandbox, "Rootout"));
        Assert.False(result.LegacyFound);
        Assert.False(Directory.Exists(Path.Combine(_sandbox, "Rootout")));
    }

    [Fact]
    public void BackupService_ListsAndDeletesLegacyBackups()
    {
        var root = Path.Combine(_sandbox, "Rootout", "backup");
        var legacyRoot = Path.Combine(_sandbox, "cbaUninstaller", "backup");
        var legacyBackup = Path.Combine(legacyRoot, "20250101_120000_OldApp");
        Directory.CreateDirectory(legacyBackup);
        File.WriteAllText(Path.Combine(legacyBackup, "manifest.json"),
            JsonSerializer.Serialize(new BackupManifest("OldApp", DateTime.UtcNow, [])));
        Directory.CreateDirectory(root);

        var service = new BackupService(root, new LeftoverSafetyGuard([_sandbox]), new FakeRegistryBackupOperations(),
            NullCleanupLogger.Instance, additionalBackupRoots: [legacyRoot]);

        var list = service.ListBackups();
        Assert.Contains(list, b => b.ProgramName == "OldApp" && !b.IsCorrupt);
        Assert.True(service.DeleteBackup(legacyBackup));
        Assert.False(Directory.Exists(legacyBackup));
        Assert.False(service.DeleteBackup(legacyRoot));
    }
}
