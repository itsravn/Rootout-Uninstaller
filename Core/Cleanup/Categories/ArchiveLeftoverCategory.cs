namespace Rootout.Core.Cleanup.Categories;

public sealed class ArchiveLeftoverCategory : CleanupCategory
{
    private readonly IReadOnlyList<string> _roots;
    private HashSet<string>? _expiredRarFoldersSnapshot;

    public ArchiveLeftoverCategory(IEnumerable<string>? roots = null, ICleanupLogger? logger = null)
        : base(logger)
    {
        _roots = roots?.ToList() ?? [Path.GetTempPath()];
    }

    public override string Id => "archive-leftovers";
    public override string Name => "Arşiv Çıkarma Kalıntıları";
    public override string Description => "Geçici klasördeki eski WinRAR (Rar$) çıkarma klasörleri";

    public override IReadOnlyList<string> Roots() => _roots;

    protected override void OnBeforeCleanRoot(string normalizedRoot, DateTime cutoff)
    {
        var snapshot = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cutoffUtc = cutoff.ToUniversalTime();

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(normalizedRoot, "Rar$*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var dirInfo = new DirectoryInfo(dir);
                    if (dirInfo.Exists &&
                        (dirInfo.Attributes & FileAttributes.ReparsePoint) == 0 &&
                        dirInfo.LastWriteTimeUtc < cutoffUtc)
                    {
                        snapshot.Add(NormalizeDirectoryPath(dir));
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        _expiredRarFoldersSnapshot = snapshot;
    }

    protected override void OnAfterCleanRoot(string normalizedRoot)
    {
        _expiredRarFoldersSnapshot = null;
    }

    protected override bool ShouldIncludePath(string fullPath, string normalizedRoot, DateTime cutoff)
    {
        return IsExpiredRarFolderPath(fullPath, normalizedRoot, cutoff, requireChildPath: true);
    }

    protected override bool ShouldInclude(FileInfo file, DateTime cutoff)
    {
        // Klasörün son değişiklik tarihi 7 günden eskiyse içindeki tüm dosyalar temizlenir.
        return true;
    }

    protected override bool ShouldDeleteEmptyDirectory(string directoryPath, string normalizedRoot, DateTime cutoff)
    {
        return IsExpiredRarFolderPath(directoryPath, normalizedRoot, cutoff, requireChildPath: false);
    }

    private bool IsExpiredRarFolderPath(string fullPath, string normalizedRoot, DateTime cutoff, bool requireChildPath)
    {
        var rootWithSep = normalizedRoot + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var relative = fullPath[rootWithSep.Length..];
        var sepIndex = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (requireChildPath && sepIndex < 0)
        {
            return false;
        }

        var firstSegment = sepIndex >= 0 ? relative[..sepIndex] : relative;
        if (!firstSegment.StartsWith("Rar$", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rarFolderPath = NormalizeDirectoryPath(Path.Combine(normalizedRoot, firstSegment));

        if (_expiredRarFoldersSnapshot is not null)
        {
            return _expiredRarFoldersSnapshot.Contains(rarFolderPath);
        }

        try
        {
            var dirInfo = new DirectoryInfo(rarFolderPath);
            if (!dirInfo.Exists || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            return dirInfo.LastWriteTimeUtc < cutoff.ToUniversalTime();
        }
        catch
        {
            return false;
        }
    }
}
