namespace Rootout.Core.Cleanup.Categories;

public sealed class UserTempCategory : CleanupCategory
{
    private readonly IReadOnlyList<string> _roots;
    private readonly IReadOnlyList<string> _excludedPaths;

    public UserTempCategory(
        IEnumerable<string>? roots = null,
        ICleanupLogger? logger = null,
        IEnumerable<string>? excludedPaths = null)
        : base(logger)
    {
        _roots = roots?.ToList() ?? [Path.GetTempPath()];
        _excludedPaths = BuildExcludedPaths(_roots, excludedPaths);
    }

    public override string Id => "user-temp";
    public override string Name => "Geçici Dosyalar";
    public override string Description => "Kullanıcı geçici klasöründeki (%TEMP%) eski dosyalar";

    public override IReadOnlyList<string> Roots() => _roots;

    protected override bool ShouldIncludePath(string fullPath, string normalizedRoot, DateTime cutoff)
    {
        return !IsInsideRarLeftoverFolder(fullPath, normalizedRoot)
            && !IsInsideSelfExtractFolder(fullPath);
    }

    protected override bool ShouldDeleteEmptyDirectory(string directoryPath, string normalizedRoot, DateTime cutoff)
    {
        return !IsInsideRarLeftoverFolder(directoryPath, normalizedRoot)
            && !IsInsideSelfExtractFolder(directoryPath);
    }

    private bool IsInsideSelfExtractFolder(string fullPath)
    {
        string normalized;
        try
        {
            normalized = NormalizeDirectoryPath(fullPath);
        }
        catch
        {
            return false;
        }

        foreach (var excluded in _excludedPaths)
        {
            if (string.Equals(normalized, excluded, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(excluded + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> BuildExcludedPaths(
        IReadOnlyList<string> roots,
        IEnumerable<string>? customExclusions)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? p)
        {
            if (string.IsNullOrWhiteSpace(p))
            {
                return;
            }

            try
            {
                set.Add(NormalizeDirectoryPath(p));
            }
            catch
            {
            }
        }

        // Tek dosya (.NET PublishSingleFile) çıkarma klasörleri: %TEMP%\.net\Rootout (ve eski adı cbaUninstaller)
        foreach (var root in roots)
        {
            if (!string.IsNullOrWhiteSpace(root))
            {
                TryAdd(Path.Combine(root, ".net", AppInfo.Name));
                TryAdd(Path.Combine(root, ".net", AppInfo.LegacyName));
            }
        }

        // Çalışan tek dosya uygulamasının kendi AppContext.BaseDirectory klasörü
        TryAdd(AppContext.BaseDirectory);

        if (customExclusions is not null)
        {
            foreach (var p in customExclusions)
            {
                TryAdd(p);
            }
        }

        return set.ToList();
    }

    internal static bool IsInsideRarLeftoverFolder(string fullPath, string normalizedRoot)
    {
        var rootWithSep = normalizedRoot + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var relative = fullPath[rootWithSep.Length..];
        var sepIndex = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        var firstSegment = sepIndex >= 0 ? relative[..sepIndex] : relative;

        if (!firstSegment.StartsWith("Rar$", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (sepIndex >= 0)
        {
            return true;
        }

        return Directory.Exists(fullPath);
    }
}
