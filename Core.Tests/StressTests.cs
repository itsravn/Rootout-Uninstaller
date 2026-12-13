using System.Text;
using Rootout.Core.Cleanup;
using Rootout.Core.Uninstall;
using Xunit;

namespace Rootout.Core.Tests;

/// <summary>
/// Dayanıklılık testleri: çok sayıda dosya, uzun yollar, Unicode adlar, kilitli/salt okunur dosyalar, junction'lar,
/// eşzamanlı işlemler, bozuk/oynanmış manifest'ler, iptal ve yarıda kalmış işlemler. Hepsi geçici sandbox içinde çalışır.
/// </summary>
public sealed class StressTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Stress_{Guid.NewGuid():N}");
    private readonly List<string> _junctions = [];
    private readonly List<string> _extraDirs = [];

    public StressTests()
    {
        Directory.CreateDirectory(Root);
    }

    private string Root => Path.Combine(_sandbox, "AppRoot");

    private string BackupRoot => Path.Combine(_sandbox, "Rootout", "backup");

    public void Dispose()
    {
        foreach (var j in _junctions)
        {
            Junction.Remove(j);
        }

        foreach (var dir in _extraDirs.Append(_sandbox))
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                }

                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private LeftoverSafetyGuard Guard() => new([Root]);

    private BackupService Service(string? backupRoot = null, LeftoverSafetyGuard? guard = null) =>
        new(backupRoot ?? BackupRoot, guard ?? Guard(), new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);

    private static LeftoverCandidate Folder(string path, long size = 1) => new(LeftoverKind.Folder, path, size, LeftoverRisk.Safe);

    private static Dictionary<string, string> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .ToDictionary(f => Path.GetRelativePath(dir, f), File.ReadAllText, StringComparer.OrdinalIgnoreCase);

    private static void CreateTree(string dir, int folders, int filesPerFolder)
    {
        for (var d = 0; d < folders; d++)
        {
            var sub = Path.Combine(dir, $"sub{d:D3}", "deeper");
            Directory.CreateDirectory(sub);
            for (var f = 0; f < filesPerFolder; f++)
            {
                File.WriteAllText(Path.Combine(sub, $"file{f:D3}.txt"), $"{d}-{f}-{new string('x', f % 17)}");
            }
        }
    }

    /// <summary>Test projesinin çıktı klasörü (depo sürücüsü). Geçici klasörle farklı sürücüdeyse kopyala+sil yolu sınanır.</summary>
    private string? OtherVolumeSandbox()
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, $"xvol_{Guid.NewGuid():N}");
        if (string.Equals(Path.GetPathRoot(baseDir), Path.GetPathRoot(_sandbox), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Directory.CreateDirectory(baseDir);
        _extraDirs.Add(baseDir);
        return baseDir;
    }

    [Fact]
    public void ThousandsOfFiles_BackupDeleteRestore_IsLossless()
    {
        var target = Path.Combine(Root, "OrbitMassive");
        CreateTree(target, folders: 60, filesPerFolder: 40);
        var before = Snapshot(target);
        Assert.Equal(2400, before.Count);

        var service = Service();
        var result = service.BackupAndDelete("Orbit", [Folder(target)]);
        Assert.Equal(1, result.DeletedCount);
        Assert.False(Directory.Exists(target));

        var restore = service.Restore(result.BackupFolderPath);
        Assert.Equal(1, restore.RestoredCount);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public void CrossVolume_ThousandsOfFiles_CopyDeleteRestore_IsLossless()
    {
        var other = OtherVolumeSandbox();
        if (other is null)
        {
            return; // Tek sürücülü makine: aynı birim yolu diğer testte sınanıyor.
        }

        var target = Path.Combine(Root, "OrbitCrossVolume");
        CreateTree(target, folders: 30, filesPerFolder: 30);
        var before = Snapshot(target);

        var service = Service(Path.Combine(other, "Rootout", "backup"));
        var result = service.BackupAndDelete("Orbit", [Folder(target)]);
        Assert.Equal(1, result.DeletedCount);
        Assert.False(Directory.Exists(target));

        Assert.Equal(1, service.Restore(result.BackupFolderPath).RestoredCount);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public void LongPaths_Over260Chars_AreHandled()
    {
        var target = Path.Combine(Root, "OrbitLongPaths");
        var deep = target;
        for (var i = 0; i < 8; i++)
        {
            deep = Path.Combine(deep, $"segment_{i}_" + new string('L', 40));
        }

        Directory.CreateDirectory(deep);
        var file = Path.Combine(deep, "very-long-file-name-" + new string('n', 60) + ".txt");
        File.WriteAllText(file, "long");
        Assert.True(file.Length > 300);

        var other = OtherVolumeSandbox();
        foreach (var backupRoot in new[] { BackupRoot, other is null ? null : Path.Combine(other, "Rootout", "backup") }.OfType<string>())
        {
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(deep);
                File.WriteAllText(file, "long");
            }

            var service = Service(backupRoot);
            var result = service.BackupAndDelete("Orbit", [Folder(target)]);
            Assert.Equal(1, result.DeletedCount);
            Assert.False(File.Exists(file));

            Assert.Equal(1, service.Restore(result.BackupFolderPath).RestoredCount);
            Assert.Equal("long", File.ReadAllText(file));
            Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public void UnicodeAndReadOnlyFiles_AreBackedUpAndRestored()
    {
        var target = Path.Combine(Root, "Örbit Çalışma Ğüşiö 日本語 🚀");
        Directory.CreateDirectory(target);
        var ro = Path.Combine(target, "salt-okunur ı.txt");
        File.WriteAllText(ro, "ro");
        File.SetAttributes(ro, FileAttributes.ReadOnly | FileAttributes.Hidden);
        var file = new LeftoverCandidate(LeftoverKind.File, Path.Combine(Root, "ayar şablonu.json"), 2, LeftoverRisk.Safe);
        File.WriteAllText(file.FullPath, "{}");
        File.SetAttributes(file.FullPath, FileAttributes.ReadOnly);

        var service = Service();
        var result = service.BackupAndDelete("Örbit", [Folder(target), file]);
        Assert.Equal(2, result.DeletedCount);
        Assert.False(Directory.Exists(target));
        Assert.False(File.Exists(file.FullPath));

        Assert.Equal(2, service.Restore(result.BackupFolderPath).RestoredCount);
        Assert.Equal("ro", File.ReadAllText(ro));
        Assert.Equal("{}", File.ReadAllText(file.FullPath));
    }

    [Fact]
    public void LockedFile_NoShare_LeavesOriginalUntouched()
    {
        var target = Path.Combine(Root, "OrbitLocked");
        CreateTree(target, 3, 5);
        var locked = Path.Combine(target, "sub000", "deeper", "file000.txt");
        var before = Snapshot(target);

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = Service().BackupAndDelete("Orbit", [Folder(target)]);
            Assert.Equal(0, result.DeletedCount);
            Assert.Equal(1, result.SkippedCount);
        }

        // Yedek alınamayan klasörün hiçbir dosyasına dokunulmaz.
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public void LockedFile_ReadShare_PartialDelete_IsRecordedAndRestorable()
    {
        var other = OtherVolumeSandbox();
        var backupRoot = other is null ? BackupRoot : Path.Combine(other, "Rootout", "backup");
        var target = Path.Combine(Root, "OrbitInUse");
        CreateTree(target, 3, 5);
        var before = Snapshot(target);
        var locked = Path.Combine(target, "sub001", "deeper", "file002.txt");

        LeftoverDeleteResult result;
        var service = Service(backupRoot);
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = service.BackupAndDelete("Orbit", [Folder(target)]);
        }

        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.True(File.Exists(locked));
        Assert.False(string.IsNullOrEmpty(result.BackupFolderPath));

        // Kısmi silme: yalnızca eksik dosyalar geri konur, var olan dosyanın üzerine yazılmaz.
        var restore = service.Restore(result.BackupFolderPath);
        Assert.Equal(0, restore.FailedCount);
        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public void JunctionInsideLeftover_TargetOutsideIsNeverTouched()
    {
        var victim = Path.Combine(_sandbox, "Victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "important.txt"), "keep");

        var target = Path.Combine(Root, "OrbitWithLink");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "own.txt"), "own");
        var link = Path.Combine(target, "linked");
        Junction.Create(link, victim);
        _junctions.Add(link);

        var other = OtherVolumeSandbox();
        var service = Service(other is null ? BackupRoot : Path.Combine(other, "Rootout", "backup"));
        service.BackupAndDelete("Orbit", [Folder(target)]);

        Assert.True(File.Exists(Path.Combine(victim, "important.txt")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(victim, "important.txt")));
    }

    [Fact]
    public void LeftoverThatIsItselfAJunction_IsRefused()
    {
        var victim = Path.Combine(_sandbox, "Victim2");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "important.txt"), "keep");
        var link = Path.Combine(Root, "OrbitJunction");
        Junction.Create(link, victim);
        _junctions.Add(link);

        Assert.False(Guard().IsAllowedFileSystemPath(link));
        var result = Service().BackupAndDelete("Orbit", [Folder(link)], backupMode: BackupMode.Off);

        Assert.Equal(0, result.DeletedCount);
        Assert.True(File.Exists(Path.Combine(victim, "important.txt")));
    }

    [Fact]
    public void BackupRootThroughJunction_DeletesNothing()
    {
        var realBackup = Path.Combine(_sandbox, "realbackup");
        Directory.CreateDirectory(realBackup);
        var link = Path.Combine(_sandbox, "bklink");
        Junction.Create(link, realBackup);
        _junctions.Add(link);

        var target = Path.Combine(Root, "OrbitKeep");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "a");

        var result = Service(Path.Combine(link, "Rootout", "backup")).BackupAndDelete("Orbit", [Folder(target)]);

        Assert.Equal(0, result.DeletedCount);
        Assert.True(File.Exists(Path.Combine(target, "a.txt")));
    }

    [Fact]
    public void ParallelBackups_SameSecond_GetDistinctFoldersAndIntactManifests()
    {
        const int count = 12;
        var targets = Enumerable.Range(0, count).Select(i => Path.Combine(Root, $"OrbitParallel{i:D2}")).ToList();
        foreach (var t in targets)
        {
            CreateTree(t, 2, 3);
        }

        var results = new LeftoverDeleteResult[count];
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = count }, i =>
        {
            results[i] = Service().BackupAndDelete("Orbit", [Folder(targets[i])]);
        });

        Assert.All(results, r => Assert.Equal(1, r.DeletedCount));
        Assert.Equal(count, results.Select(r => r.BackupFolderPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var listed = Service().ListBackups();
        Assert.Equal(count, listed.Count);
        Assert.All(listed, b => Assert.False(b.IsCorrupt));
        Assert.All(listed, b => Assert.Equal(1, b.ItemCount));

        Parallel.For(0, count, i => Assert.Equal(1, Service().Restore(results[i].BackupFolderPath).RestoredCount));
        Assert.All(targets, t => Assert.True(Directory.Exists(t)));
    }

    [Fact]
    public void SameItemDeletedConcurrently_NeverLosesData()
    {
        var target = Path.Combine(Root, "OrbitRace");
        CreateTree(target, 5, 10);
        var before = Snapshot(target);

        var results = new LeftoverDeleteResult[4];
        Parallel.For(0, 4, i => results[i] = Service().BackupAndDelete("Orbit", [Folder(target)]));

        // Birden fazla iş "silindi" diyebilir (her biri tam bir kopya aldıysa); önemli olan hiçbir verinin kaybolmaması.
        Assert.True(results.Sum(r => r.DeletedCount) >= 1);
        Assert.False(Directory.Exists(target) && Snapshot(target).Count == before.Count);

        // Silinen ne varsa bir yedekte olmalı: tüm yedekler geri yüklenince orijinal tam olarak geri gelir.
        foreach (var r in results.Where(r => !string.IsNullOrEmpty(r.BackupFolderPath)))
        {
            Service().Restore(r.BackupFolderPath);
        }

        Assert.Equal(before, Snapshot(target));
    }

    [Fact]
    public void Cancellation_MidBatch_LosesNothing()
    {
        var targets = Enumerable.Range(0, 6).Select(i => Path.Combine(Root, $"OrbitCancel{i}")).ToList();
        var snapshots = new Dictionary<string, Dictionary<string, string>>();
        foreach (var t in targets)
        {
            CreateTree(t, 4, 10);
            snapshots[t] = Snapshot(t);
        }

        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p =>
        {
            if (p.ItemIndex >= 3)
            {
                cts.Cancel();
            }
        });

        var service = Service();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            service.BackupAndDelete("Orbit", targets.Select(t => Folder(t)).ToList(), cts.Token, progress));

        var backup = Assert.Single(service.ListBackups());
        Assert.False(backup.IsCorrupt);
        Assert.True(backup.ItemCount >= 1);
        service.Restore(backup.FolderPath);

        foreach (var t in targets)
        {
            Assert.Equal(snapshots[t], Snapshot(t));
        }
    }

    [Fact]
    public void CrashLeftovers_TruncatedManifestAndTempFile_AreHandledGracefully()
    {
        var target = Path.Combine(Root, "OrbitCrash");
        CreateTree(target, 1, 3);
        var service = Service();
        var result = service.BackupAndDelete("Orbit", [Folder(target)]);
        var manifest = Path.Combine(result.BackupFolderPath, "manifest.json");

        // Yazım sırasında çöken süreç: yarım manifest ve artık .tmp dosyası.
        File.WriteAllText(manifest + ".tmp", "{\"ProgramName\":");
        var text = File.ReadAllText(manifest);
        File.WriteAllText(manifest, text[..(text.Length / 2)]);

        var listed = Assert.Single(service.ListBackups());
        Assert.True(listed.IsCorrupt);
        var restore = service.Restore(result.BackupFolderPath);
        Assert.Equal(0, restore.RestoredCount);
        Assert.Equal(1, restore.FailedCount);

        // Bozuk yedek yine de güvenle silinebilir.
        Assert.True(service.DeleteBackup(result.BackupFolderPath));
    }

    [Theory]
    [InlineData("windows")]
    [InlineData("system32")]
    [InlineData("outside")]
    [InlineData("traversal")]
    [InlineData("root")]
    [InlineData("hklmRun")]
    [InlineData("hkcuRoot")]
    public void TamperedManifest_NeverWritesOutsideAllowedTargets(string attack)
    {
        var target = Path.Combine(Root, "OrbitTamper");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "a");
        var reg = new FakeRegistryBackupOperations();
        var service = new BackupService(BackupRoot, Guard(), reg, NullCleanupLogger.Instance);
        var result = service.BackupAndDelete("Orbit", [Folder(target)]);
        var manifestPath = Path.Combine(result.BackupFolderPath, "manifest.json");

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var (original, relative, kind) = attack switch
        {
            "windows" => (Path.Combine(winDir, "OrbitEvil"), "files\\001_OrbitTamper", 0),
            "system32" => (Path.Combine(winDir, "System32", "OrbitEvil.dll"), "files\\001_OrbitTamper\\a.txt", 1),
            "outside" => (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "OrbitEvil.exe"), "files\\001_OrbitTamper\\a.txt", 1),
            "traversal" => (Path.Combine(Root, "OrbitRestored"), "..\\..\\..\\..\\Windows\\win.ini", 1),
            "root" => (Root, "files\\001_OrbitTamper", 0),
            "hklmRun" => (@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\Evil", "files\\001_OrbitTamper\\a.txt", 2),
            _ => (@"HKCU\Software", "files\\001_OrbitTamper\\a.txt", 2)
        };

        var json = $$"""{"ProgramName":"Orbit","CreatedAtUtc":"2026-12-13T18:00:00Z","Items":[{"OriginalPath":"{{original.Replace("\\", "\\\\")}}","BackupRelativePath":"{{relative.Replace("\\", "\\\\")}}","Kind":{{kind}},"SizeBytes":1}]}""";
        File.WriteAllText(manifestPath, json, Encoding.UTF8);

        var restore = service.Restore(result.BackupFolderPath);

        Assert.Equal(0, restore.RestoredCount);
        Assert.Equal(1, restore.FailedCount);
        Assert.False(File.Exists(original) && attack is "system32" or "outside");
        Assert.Empty(reg.ExistingKeys);
        Assert.False(Directory.Exists(Path.Combine(Root, "OrbitRestored")));
    }

    [Fact]
    public void RestoreTargetBehindJunction_IsRefused()
    {
        var victim = Path.Combine(_sandbox, "Victim3");
        Directory.CreateDirectory(victim);

        var target = Path.Combine(Root, "Vendor", "OrbitData");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "a");
        var service = Service();
        var result = service.BackupAndDelete("Orbit", [Folder(target)]);
        Assert.Equal(1, result.DeletedCount);

        // Kullanıcı (veya kötü amaçlı bir program) üst klasörü junction ile değiştirir.
        Directory.Delete(Path.Combine(Root, "Vendor"), recursive: true);
        var link = Path.Combine(Root, "Vendor");
        Junction.Create(link, victim);
        _junctions.Add(link);

        var restore = service.Restore(result.BackupFolderPath);
        Assert.Equal(0, restore.RestoredCount);
        Assert.False(Directory.Exists(Path.Combine(victim, "OrbitData")));
    }

    [Fact]
    public void RepeatedScanDeleteRestoreCycles_StayConsistent()
    {
        var target = Path.Combine(Root, "OrbitCycle");
        CreateTree(target, 3, 4);
        var before = Snapshot(target);
        var service = Service();

        for (var i = 0; i < 15; i++)
        {
            var result = service.BackupAndDelete("Orbit", [Folder(target)], backupMode: BackupMode.Always);
            Assert.Equal(1, result.DeletedCount);
            Assert.Equal(1, service.Restore(result.BackupFolderPath).RestoredCount);
            Assert.True(service.DeleteBackup(result.BackupFolderPath));
        }

        Assert.Equal(before, Snapshot(target));
        Assert.Empty(service.ListBackups());
    }

    private sealed class SyncProgress(Action<BackupProgress> onReport) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value) => onReport(value);
    }
}
