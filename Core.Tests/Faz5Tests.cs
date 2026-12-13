using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;
using Rootout.Core.Programs;
using Rootout.Core.Settings;
using Rootout.Core.Uninstall;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class Faz5Tests : IDisposable
{
    private readonly string _sandbox;

    public Faz5Tests()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Faz5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandbox);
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
    public void SettingsService_RoundTrip_MissingFile_CorruptJson_UnknownFields()
    {
        var path = Path.Combine(_sandbox, "settings.json");
        var service = new SettingsService(path);

        // Dosya yok -> varsayılanlar (System + kültüre göre dil)
        var missingTr = service.Load(CultureInfo.GetCultureInfo("tr-TR"));
        Assert.Equal(AppThemeMode.System, missingTr.Theme);
        Assert.Equal("tr", missingTr.Language);

        var missingEn = service.Load(CultureInfo.GetCultureInfo("en-US"));
        Assert.Equal(AppThemeMode.System, missingEn.Theme);
        Assert.Equal("en", missingEn.Language);

        // Yazma / okuma gidiş dönüşü
        service.Save(new AppSettings(AppThemeMode.Light, "en"));
        var loaded = service.Load();
        Assert.Equal(AppThemeMode.Light, loaded.Theme);
        Assert.Equal("en", loaded.Language);

        // Bilinmeyen alanlar hata vermeden yok sayılır
        File.WriteAllText(path, """{ "Theme": "Dark", "Language": "tr", "UnknownFutureField": 12345 }""");
        var withUnknown = service.Load();
        Assert.Equal(AppThemeMode.Dark, withUnknown.Theme);
        Assert.Equal("tr", withUnknown.Language);

        // Bozuk JSON -> çökmez, varsayılanlara döner
        File.WriteAllText(path, "{ not valid json !!!");
        var corrupt = service.Load(CultureInfo.GetCultureInfo("tr-TR"));
        Assert.Equal(AppThemeMode.System, corrupt.Theme);
        Assert.Equal("tr", corrupt.Language);
    }

    [Fact]
    public void BackupService_ListBackups_HandlesValidCorruptEmptyAndSortsNewestFirst()
    {
        var backupRoot = Path.Combine(_sandbox, "backups");
        var service = new BackupService(backupRoot, new LeftoverSafetyGuard(), new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);

        // Klasör henüz yok / boş
        Assert.Empty(service.ListBackups());
        Directory.CreateDirectory(backupRoot);
        Assert.Empty(service.ListBackups());

        // Eski geçerli yedek
        var oldDir = Path.Combine(backupRoot, "20260101_100000_OldApp");
        Directory.CreateDirectory(oldDir);
        var oldManifest = new BackupManifest("OldApp", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
        [
            new BackupManifestItem(@"C:\Fake\OldApp", "files\\001_OldApp", LeftoverKind.Folder, 1024)
        ]);
        File.WriteAllText(Path.Combine(oldDir, "manifest.json"), JsonSerializer.Serialize(oldManifest));

        // Yeni geçerli yedek
        var newDir = Path.Combine(backupRoot, "20261201_120000_NewApp");
        Directory.CreateDirectory(newDir);
        var newManifest = new BackupManifest("NewApp", new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc),
        [
            new BackupManifestItem(@"C:\Fake\NewApp", "files\\001_NewApp", LeftoverKind.Folder, 4096)
        ]);
        File.WriteAllText(Path.Combine(newDir, "manifest.json"), JsonSerializer.Serialize(newManifest));

        // Bozuk manifest
        var corruptDir = Path.Combine(backupRoot, "20260601_090000_CorruptApp");
        Directory.CreateDirectory(corruptDir);
        File.WriteAllText(Path.Combine(corruptDir, "manifest.json"), "{{broken");
        Directory.SetLastWriteTimeUtc(corruptDir, new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc));

        var list = service.ListBackups();
        Assert.Equal(3, list.Count);
        Assert.Equal("NewApp", list[0].ProgramName);
        Assert.False(list[0].IsCorrupt);
        Assert.True(list[1].IsCorrupt);
        Assert.Equal("OldApp", list[2].ProgramName);
        Assert.False(list[2].IsCorrupt);
    }

    [Fact]
    public void BackupService_DeleteBackup_OnlyAllowsInsideBackupRoot()
    {
        var backupRoot = Path.Combine(_sandbox, "backups-del");
        var outsideDir = Path.Combine(_sandbox, "outside");
        Directory.CreateDirectory(backupRoot);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "keep.txt"), "safe");

        var validBackup = Path.Combine(backupRoot, "20261210_100000_TestApp");
        Directory.CreateDirectory(validBackup);
        File.WriteAllText(Path.Combine(validBackup, "manifest.json"), "{}");

        var junction = Path.Combine(backupRoot, "20261210_100001_Link");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{outsideDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit();

        var service = new BackupService(backupRoot, new LeftoverSafetyGuard(), new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);

        // Kökün kendisi, dış yol, path traversal ve junction reddedilir
        Assert.False(service.DeleteBackup(backupRoot));
        Assert.False(service.DeleteBackup(outsideDir));
        Assert.False(service.DeleteBackup(Path.Combine(backupRoot, "..", "outside")));
        Assert.False(service.DeleteBackup(junction));
        Assert.True(Directory.Exists(backupRoot));
        Assert.True(File.Exists(Path.Combine(outsideDir, "keep.txt")));

        // Kök içindeki geçerli yedek silinir
        Assert.True(service.DeleteBackup(validBackup));
        Assert.False(Directory.Exists(validBackup));

        Directory.Delete(junction);
    }

    [Fact]
    public void LocalizationService_TurkishAndEnglishHaveIdenticalKeySets()
    {
        var trKeys = new HashSet<string>(LocalizationService.GetKeys("tr"), StringComparer.Ordinal);
        var enKeys = new HashSet<string>(LocalizationService.GetKeys("en"), StringComparer.Ordinal);

        var missingInEn = trKeys.Except(enKeys).ToList();
        var missingInTr = enKeys.Except(trKeys).ToList();

        Assert.Empty(missingInEn);
        Assert.Empty(missingInTr);
        Assert.NotEmpty(trKeys);
    }

    [Fact]
    public void Formatters_WorkInBothTurkishAndEnglish()
    {
        // Boyut
        Assert.Equal("Temiz", ByteSizeFormatter.Format(0, "tr"));
        Assert.Equal("Clean", ByteSizeFormatter.Format(0, "en"));
        Assert.Equal("1,2 GB", ByteSizeFormatter.Format((long)(1.2 * 1024 * 1024 * 1024), "tr"));
        Assert.Equal("1.2 GB", ByteSizeFormatter.Format((long)(1.2 * 1024 * 1024 * 1024), "en"));

        // Son kullanım
        var refUtc = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal("Bugün", LastUsedFormatter.Format(refUtc, refUtc, "tr"));
        Assert.Equal("Today", LastUsedFormatter.Format(refUtc, refUtc, "en"));
        Assert.Equal("Dün", LastUsedFormatter.Format(refUtc.AddDays(-1), refUtc, "tr"));
        Assert.Equal("Yesterday", LastUsedFormatter.Format(refUtc.AddDays(-1), refUtc, "en"));
        Assert.Equal("5 gün önce", LastUsedFormatter.Format(refUtc.AddDays(-5), refUtc, "tr"));
        Assert.Equal("5 days ago", LastUsedFormatter.Format(refUtc.AddDays(-5), refUtc, "en"));
        Assert.Equal("2 ay önce", LastUsedFormatter.Format(refUtc.AddDays(-65), refUtc, "tr"));
        Assert.Equal("2 months ago", LastUsedFormatter.Format(refUtc.AddDays(-65), refUtc, "en"));
        Assert.Equal("1 yıl önce", LastUsedFormatter.Format(refUtc.AddDays(-400), refUtc, "tr"));
        Assert.Equal("1 years ago", LastUsedFormatter.Format(refUtc.AddDays(-400), refUtc, "en"));
        Assert.Equal("Bilinmiyor", LastUsedFormatter.Format(null, refUtc, "tr"));
        Assert.Equal("Unknown", LastUsedFormatter.Format(null, refUtc, "en"));
    }
}
