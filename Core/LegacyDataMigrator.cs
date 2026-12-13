namespace Rootout.Core;

public sealed record LegacyMigrationResult(bool LegacyFound, int MovedCount, int FailedCount, bool LegacyFolderRemoved);

/// <summary>
/// Ad değişikliği sonrası tek seferlik taşıma: %LOCALAPPDATA%\cbaUninstaller → %LOCALAPPDATA%\Rootout.
/// Yeni klasör yoksa eski klasör bütünüyle taşınır. Varsa yalnızca yenisinde OLMAYAN öğeler taşınır
/// (hiçbir şeyin üzerine yazılmaz); "backup" klasöründe yedekler tek tek birleştirilir.
/// Taşınamayan yedekler eski yerinde kalır ve Geri alma sayfası onları da okumaya devam eder.
/// </summary>
public static class LegacyDataMigrator
{
    public static LegacyMigrationResult Migrate(string? legacyDirectory = null, string? newDirectory = null)
    {
        var legacy = legacyDirectory ?? AppInfo.LegacyDataDirectory;
        var target = newDirectory ?? AppInfo.DataDirectory;

        try
        {
            if (!Directory.Exists(legacy) || IsReparsePoint(legacy) ||
                string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            {
                return new LegacyMigrationResult(false, 0, 0, false);
            }
        }
        catch
        {
            return new LegacyMigrationResult(false, 0, 0, false);
        }

        if (!Directory.Exists(target))
        {
            try
            {
                var parent = Path.GetDirectoryName(Path.GetFullPath(target));
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                Directory.Move(legacy, target);
                return new LegacyMigrationResult(true, 1, 0, true);
            }
            catch
            {
                // Kilitli bir dosya (ör. açık günlük) varsa öğe öğe taşımaya geç.
            }
        }

        var moved = 0;
        var failed = 0;
        MergeDirectory(legacy, target, ref moved, ref failed, depth: 0);
        var removed = TryDeleteIfEmpty(Path.Combine(legacy, "backup")) | TryDeleteIfEmpty(legacy);
        return new LegacyMigrationResult(true, moved, failed, removed && !Directory.Exists(legacy));
    }

    private static void MergeDirectory(string source, string destination, ref int moved, ref int failed, int depth)
    {
        try
        {
            Directory.CreateDirectory(destination);
        }
        catch
        {
            failed++;
            return;
        }

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(source).ToList();
        }
        catch
        {
            failed++;
            return;
        }

        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            var dest = Path.Combine(destination, name);
            try
            {
                if (IsReparsePoint(entry))
                {
                    continue;
                }

                var isDirectory = Directory.Exists(entry);
                if (File.Exists(dest) || Directory.Exists(dest))
                {
                    // Aynı adlı klasörler (backup, logs) bir seviye içeride birleştirilir; dosyaların üzerine yazılmaz.
                    if (isDirectory && Directory.Exists(dest) && depth == 0)
                    {
                        MergeDirectory(entry, dest, ref moved, ref failed, depth + 1);
                        TryDeleteIfEmpty(entry);
                    }

                    continue;
                }

                if (isDirectory)
                {
                    Directory.Move(entry, dest);
                }
                else
                {
                    File.Move(entry, dest);
                }

                moved++;
            }
            catch
            {
                failed++;
            }
        }
    }

    private static bool TryDeleteIfEmpty(string path)
    {
        try
        {
            if (Directory.Exists(path) && !IsReparsePoint(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }
}
