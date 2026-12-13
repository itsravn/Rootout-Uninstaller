using System.Globalization;
using System.Text;
using Rootout.Core.Cleanup;
using Rootout.Core.Programs;

namespace Rootout.Core.Uninstall;

public enum OrphanCategory
{
    /// <summary>Belgeler, Belgeler\My Games ve Saved Games altındaki klasörler.</summary>
    Documents,

    /// <summary>Steam / Epic / GOG kütüphanelerinde artık yüklü bir oyuna ait olmayan klasörler.</summary>
    GameLibrary
}

/// <param name="OwnerName">Bağlı olduğu uygulama (biliniyorsa) veya platform.</param>
/// <param name="Reason">Neden bu uygulamaya bağlandığı / neden sahipsiz sayıldığı.</param>
public sealed record OrphanItem(
    string FullPath,
    long SizeBytes,
    OrphanCategory Category,
    string OwnerName,
    string Reason,
    LeftoverRisk Risk)
{
    public LeftoverCandidate ToCandidate() => new(
        LeftoverKind.Folder,
        FullPath,
        SizeBytes,
        Risk,
        Reason,
        OwnerName,
        Category == OrphanCategory.Documents ? LeftoverLocation.Documents : LeftoverLocation.GameLibrary);
}

/// <summary>
/// Kaldırılmış uygulamalardan geride kalan, artık hiçbir yüklü programa ait olmayan klasörleri bulur:
/// - Belgeler: yalnızca Rootout geçmişinde kaldırıldığı bilinen bir programla eşleşen klasörler.
/// - Belgeler\My Games ve Saved Games: geçmişle eşleşen veya hiçbir yüklü programla eşleşmeyen oyun klasörleri.
/// - Oyun kütüphaneleri: Steam'de appmanifest'i olmayan steamapps\common klasörleri, shadercache / workshop kimlik
///   klasörleri; Epic / GOG kayıtlarında karşılığı olmayan oyun klasörleri.
/// Hiçbir şey silmez; silme her zaman BackupService ile (önce yedek) yapılır.
/// </summary>
public sealed class OrphanDataScanner
{
    private static readonly EnumerationOptions SizeEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private static readonly HashSet<string> LauncherSystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Launcher", "DirectXRedist", "EpicOnlineServices", "Epic Online Services", "Steamworks Shared",
        "GOG Galaxy", "Galaxy", "Dependencies"
    };

    private readonly LeftoverSafetyGuard _guard;
    private readonly GameLibraryLocator? _gameLibraries;
    private readonly IReadOnlyList<string> _documentsRoots;
    private readonly IReadOnlyList<string> _gameDataRoots;
    private readonly ICleanupLogger _logger;

    /// <param name="documentsRoots">Belgeler klasörü (yalnızca geçmişle eşleşenler listelenir).</param>
    /// <param name="gameDataRoots">My Games / Saved Games gibi oyun veri klasörleri.</param>
    public OrphanDataScanner(
        LeftoverSafetyGuard guard,
        GameLibraryLocator? gameLibraries = null,
        IEnumerable<string>? documentsRoots = null,
        IEnumerable<string>? gameDataRoots = null,
        ICleanupLogger? logger = null)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _gameLibraries = gameLibraries;
        _logger = logger ?? new FileCleanupLogger();

        if (documentsRoots is null && gameDataRoots is null)
        {
            var defaults = LeftoverSafetyGuard.GetDefaultDocumentRoots();
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            _documentsRoots = string.IsNullOrWhiteSpace(documents) ? [] : [documents];
            _gameDataRoots = defaults.Where(d => !string.Equals(d, documents, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        else
        {
            _documentsRoots = documentsRoots?.ToList() ?? [];
            _gameDataRoots = gameDataRoots?.ToList() ?? [];
        }
    }

    public IReadOnlyList<OrphanItem> Scan(
        IReadOnlyList<InstalledProgram> installedPrograms,
        IReadOnlyList<UninstalledProgramRecord> history,
        CancellationToken cancellationToken = default,
        IProgress<double>? progress = null)
    {
        // İlerleme: kayıt okuma %5, Belgeler %35, Steam %40, Epic %10, GOG %10 (atlanan aşama atlanır).
        var tracker = new ProgressTracker(progress);
        tracker.Report(0);
        var items = new List<OrphanItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Oyun başlatıcı kayıtları (okunabildiyse) "hâlâ yüklü" kanıtına eklenir.
        var steamLibraries = SafeGet(() => _gameLibraries?.GetSteamAppsFolders(), "SteamLibraries") ?? [];
        var steamManifests = new List<SteamAppManifest>();
        var steamManifestsComplete = true;
        foreach (var lib in steamLibraries)
        {
            var manifests = _gameLibraries!.TryGetSteamManifests(lib);
            if (manifests is null)
            {
                steamManifestsComplete = false;
                continue;
            }

            steamManifests.AddRange(manifests);
        }

        var epicInstalls = SafeGet(() => _gameLibraries?.TryGetEpicInstalls(), "Epic");
        var gogInstalls = SafeGet(() => _gameLibraries?.TryGetGogInstalls(), "Gog");

        var installedTokens = BuildInstalledTokens(installedPrograms, steamManifests, epicInstalls, gogInstalls);
        var installedDirs = installedPrograms
            .Select(p => ProgramParsingHelpers.NormalizeDirectoryPath(p.InstallLocation))
            .Concat(steamManifests.Select(m => m.InstallPath))
            .Concat(epicInstalls?.Select(i => i.InstallLocation) ?? [])
            .Concat(gogInstalls?.Select(i => i.InstallLocation) ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .ToList();

        tracker.SetPhase(0.05, 0.35);
        ScanDocuments(installedTokens, installedDirs, history, items, seen, cancellationToken, tracker);

        tracker.SetPhase(0.40, 0.40);
        if (steamManifestsComplete)
        {
            ScanSteam(steamLibraries, steamManifests, installedDirs, history, items, seen, cancellationToken, tracker);
        }

        tracker.SetPhase(0.80, 0.10);
        if (epicInstalls is not null)
        {
            var roots = SafeGet(() => _gameLibraries!.GetEpicLibraryRoots(), "EpicRoots") ?? [];
            ScanLauncherRoots("Epic Games", roots, installedDirs, history, items, seen, cancellationToken, tracker);
        }

        tracker.SetPhase(0.90, 0.10);
        if (gogInstalls is not null)
        {
            var roots = SafeGet(() => _gameLibraries!.GetGogLibraryRoots(), "GogRoots") ?? [];
            ScanLauncherRoots("GOG", roots, installedDirs, history, items, seen, cancellationToken, tracker);
        }

        tracker.SetPhase(1.0, 0);

        return items
            .OrderBy(i => i.Category)
            .ThenBy(i => i.Risk)
            .ThenBy(i => i.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void ScanDocuments(
        List<string> installedTokens,
        List<string> installedDirs,
        IReadOnlyList<UninstalledProgramRecord> history,
        List<OrphanItem> items,
        HashSet<string> seen,
        CancellationToken cancellationToken,
        ProgressTracker tracker)
    {
        // Belgeler kökü: kullanıcının kendi klasörleri de burada olduğu için YALNIZCA geçmiş kanıtıyla listelenir.
        var rootCount = _documentsRoots.Count + _gameDataRoots.Count;
        var rootIndex = 0;
        foreach (var root in _documentsRoots)
        {
            foreach (var dir in tracker.Track(EnumerateChildDirectories(root), rootIndex++, rootCount))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                if (IsInUse(name, dir, installedTokens, installedDirs) || !_guard.IsAllowedFileSystemPath(dir))
                {
                    continue;
                }

                var match = MatchHistory(name, history);
                if (match is null)
                {
                    continue;
                }

                AddItem(items, seen, dir, OrphanCategory.Documents, match.Value.Record.DisplayName,
                    $"Belgeler'de; adı \"{match.Value.Record.DisplayName}\" ile eşleşiyor ve bu program {FormatDate(match.Value.Record.UninstalledAtUtc)} tarihinde kaldırıldı",
                    LeftoverRisk.Uncertain, cancellationToken);
            }
        }

        // My Games / Saved Games: oyun kayıt ve ayar klasörleri.
        foreach (var root in _gameDataRoots)
        {
            var rootName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
            foreach (var dir in tracker.Track(EnumerateChildDirectories(root), rootIndex++, rootCount))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                if (IsInUse(name, dir, installedTokens, installedDirs) || !_guard.IsAllowedFileSystemPath(dir))
                {
                    continue;
                }

                var match = MatchHistory(name, history);
                if (match is not null)
                {
                    AddItem(items, seen, dir, OrphanCategory.Documents, match.Value.Record.DisplayName,
                        $"{rootName} içinde; adı \"{match.Value.Record.DisplayName}\" ile eşleşiyor ve bu program {FormatDate(match.Value.Record.UninstalledAtUtc)} tarihinde kaldırıldı",
                        match.Value.Exact ? LeftoverRisk.Safe : LeftoverRisk.Uncertain, cancellationToken);
                    continue;
                }

                AddItem(items, seen, dir, OrphanCategory.Documents, "Bilinmeyen oyun",
                    $"{rootName} içinde ama yüklü hiçbir program veya oyunla eşleşmedi (Microsoft Store/Xbox oyunları listede görünmeyebilir)",
                    LeftoverRisk.Uncertain, cancellationToken);
            }
        }
    }

    private void ScanSteam(
        IReadOnlyList<string> steamLibraries,
        List<SteamAppManifest> manifests,
        List<string> installedDirs,
        IReadOnlyList<UninstalledProgramRecord> history,
        List<OrphanItem> items,
        HashSet<string> seen,
        CancellationToken cancellationToken,
        ProgressTracker tracker)
    {
        var installedFolderNames = new HashSet<string>(manifests.Select(m => m.InstallDir), StringComparer.OrdinalIgnoreCase);
        var installedAppIds = new HashSet<string>(manifests.Select(m => m.AppId), StringComparer.OrdinalIgnoreCase);

        // Her kütüphane 3 parça: common, shadercache, workshop\content.
        var partCount = steamLibraries.Count * 3;
        var partIndex = 0;
        foreach (var steamApps in steamLibraries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 1) steamapps\common\<oyun>: appmanifest'i olmayan oyun klasörü
            foreach (var dir in tracker.Track(EnumerateChildDirectories(Path.Combine(steamApps, "common")), partIndex++, partCount))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                if (installedFolderNames.Contains(name) ||
                    LauncherSystemFolders.Contains(name) ||
                    ContainsInstalledDir(dir, installedDirs) ||
                    !_guard.IsAllowedFileSystemPath(dir))
                {
                    continue;
                }

                var match = MatchHistory(name, history);
                var owner = match?.Record.DisplayName ?? $"Steam oyunu ({name})";
                AddItem(items, seen, dir, OrphanCategory.GameLibrary, owner,
                    "steamapps\\common içinde ama Steam'de bu klasörü kullanan yüklü bir oyun yok (appmanifest bulunamadı); oyun kaldırılmış, klasör kalmış",
                    match is { Exact: true } ? LeftoverRisk.Safe : LeftoverRisk.Uncertain, cancellationToken);
            }

            // 2) shadercache\<appid>, workshop\content\<appid>: yüklü olmayan uygulama kimlikleri
            foreach (var (subPath, label) in new[]
                     {
                         (Path.Combine(steamApps, "shadercache"), "gölgelendirici önbelleği"),
                         (Path.Combine(steamApps, "workshop", "content"), "Workshop içerikleri")
                     })
            {
                foreach (var dir in tracker.Track(EnumerateChildDirectories(subPath), partIndex++, partCount))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var appId = Path.GetFileName(dir);
                    if (!appId.All(char.IsAsciiDigit) || installedAppIds.Contains(appId))
                    {
                        continue;
                    }

                    if (!_guard.IsAllowedFileSystemPath(dir) && !_guard.AllowExactPath(dir))
                    {
                        continue;
                    }

                    if (!_guard.IsAllowedFileSystemPath(dir))
                    {
                        continue;
                    }

                    AddItem(items, seen, dir, OrphanCategory.GameLibrary, $"Steam uygulaması #{appId}",
                        $"Steam {label}; {appId} kimlikli uygulama hiçbir kütüphanede yüklü değil",
                        LeftoverRisk.Uncertain, cancellationToken);
                }
            }
        }
    }

    private void ScanLauncherRoots(
        string launcher,
        IReadOnlyList<string> roots,
        List<string> installedDirs,
        IReadOnlyList<UninstalledProgramRecord> history,
        List<OrphanItem> items,
        HashSet<string> seen,
        CancellationToken cancellationToken,
        ProgressTracker tracker)
    {
        var rootIndex = 0;
        foreach (var root in roots)
        {
            foreach (var dir in tracker.Track(EnumerateChildDirectories(root), rootIndex++, roots.Count))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                if (LauncherSystemFolders.Contains(name) ||
                    ContainsInstalledDir(dir, installedDirs) ||
                    installedDirs.Any(d => IsSameOrInside(dir, d)) ||
                    !_guard.IsAllowedFileSystemPath(dir))
                {
                    continue;
                }

                var match = MatchHistory(name, history);
                AddItem(items, seen, dir, OrphanCategory.GameLibrary, match?.Record.DisplayName ?? $"{launcher} oyunu ({name})",
                    $"{launcher} oyun klasöründe ama {launcher} kayıtlarında karşılığı yok (doğrulanmadı: başlatıcı kayıt biçimi değişmiş olabilir)",
                    LeftoverRisk.Uncertain, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Aşama tabanlı, yalnızca ileri giden ilerleme bildirimi (0..1). Her aşama kendi payını
    /// kök klasörlere, kök klasör payını da içindeki alt klasörlere eşit böler.
    /// </summary>
    private sealed class ProgressTracker(IProgress<double>? progress)
    {
        private double _start;
        private double _span;
        private double _last = -1;

        public void SetPhase(double start, double span)
        {
            _start = start;
            _span = span;
            Report(0);
        }

        public void Report(double fractionOfPhase)
        {
            if (progress is null)
            {
                return;
            }

            var value = Math.Clamp(_start + (_span * Math.Clamp(fractionOfPhase, 0, 1)), 0, 1);
            // Çok sık UI bildirimi yapmamak için en az %0,5 artışta (veya bitişte) bildir.
            if (value <= _last || (value - _last < 0.005 && value < 1))
            {
                return;
            }

            _last = value;
            progress.Report(value);
        }

        /// <summary>Listeyi dolaşırken her öğe işlendikten sonra ilerleme bildirir.</summary>
        public IEnumerable<string> Track(IEnumerable<string> directories, int partIndex, int partCount)
        {
            var list = directories as IList<string> ?? directories.ToList();
            var parts = Math.Max(1, partCount);
            for (var i = 0; i < list.Count; i++)
            {
                yield return list[i];
                Report((partIndex + ((i + 1.0) / list.Count)) / parts);
            }

            Report((partIndex + 1.0) / parts);
        }
    }

    // ---------------- Eşleştirme ----------------

    private static List<string> BuildInstalledTokens(
        IReadOnlyList<InstalledProgram> installed,
        IEnumerable<SteamAppManifest> steam,
        IEnumerable<LauncherGameInstall>? epic,
        IEnumerable<LauncherGameInstall>? gog)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);

        void Add(string? raw)
        {
            var compact = Compact(raw);
            if (compact.Length >= 4)
            {
                tokens.Add(compact);
            }
        }

        foreach (var p in installed)
        {
            Add(p.DisplayName);
            Add(p.Publisher);
            var dir = ProgramParsingHelpers.NormalizeDirectoryPath(p.InstallLocation);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Add(Path.GetFileName(dir));
            }
        }

        foreach (var m in steam)
        {
            Add(m.Name);
            Add(m.InstallDir);
        }

        foreach (var g in (epic ?? []).Concat(gog ?? []))
        {
            Add(g.DisplayName);
            Add(Path.GetFileName(g.InstallLocation));
        }

        return tokens.ToList();
    }

    private static bool IsInUse(string folderName, string folderPath, List<string> installedTokens, List<string> installedDirs)
    {
        if (ContainsInstalledDir(folderPath, installedDirs))
        {
            return true;
        }

        var compact = Compact(folderName);
        if (compact.Length < 4)
        {
            // Çok kısa/anlamsız adlar hakkında karar verilemez: kullanımda say (dokunma).
            return true;
        }

        return installedTokens.Any(t => t == compact || t.Contains(compact, StringComparison.Ordinal) || compact.Contains(t, StringComparison.Ordinal));
    }

    private static (UninstalledProgramRecord Record, bool Exact)? MatchHistory(string folderName, IReadOnlyList<UninstalledProgramRecord> history)
    {
        var compact = Compact(folderName);
        if (compact.Length < 4)
        {
            return null;
        }

        (UninstalledProgramRecord Record, bool Exact)? partial = null;
        foreach (var record in history.OrderByDescending(r => r.UninstalledAtUtc))
        {
            var names = new[]
            {
                Compact(record.DisplayName),
                Compact(Path.GetFileName(ProgramParsingHelpers.NormalizeDirectoryPath(record.InstallLocation)))
            };

            foreach (var name in names.Where(n => n.Length >= 4))
            {
                if (name == compact)
                {
                    return (record, true);
                }

                if (partial is null && (name.Contains(compact, StringComparison.Ordinal) || compact.Contains(name, StringComparison.Ordinal)))
                {
                    partial = (record, false);
                }
            }
        }

        return partial;
    }

    /// <summary>Karşılaştırma için: sürüm/mimari ekleri atılır, yalnızca harf ve rakamlar küçük harfle bırakılır.</summary>
    public static string Compact(string? raw)
    {
        var normalized = LeftoverScanner.NormalizeName(raw);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLower(ch, CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    private static bool ContainsInstalledDir(string folder, List<string> installedDirs)
        => installedDirs.Any(d => IsSameOrInside(d, folder));

    private static bool IsSameOrInside(string path, string folder)
    {
        var p = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var f = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(p, f, StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- Yardımcılar ----------------

    private IEnumerable<string> EnumerateChildDirectories(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return [];
        }

        try
        {
            var di = new DirectoryInfo(root);
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return [];
            }

            return Directory.EnumerateDirectories(root)
                .Where(d =>
                {
                    try
                    {
                        return (File.GetAttributes(d) & (FileAttributes.ReparsePoint | FileAttributes.System)) == 0;
                    }
                    catch
                    {
                        return false;
                    }
                })
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("OrphanScan", "EnumerateDirectories", root, ex.GetType().Name);
            return [];
        }
    }

    private void AddItem(
        List<OrphanItem> items,
        HashSet<string> seen,
        string path,
        OrphanCategory category,
        string owner,
        string reason,
        LeftoverRisk risk,
        CancellationToken cancellationToken)
    {
        if (!seen.Add(path))
        {
            return;
        }

        items.Add(new OrphanItem(path, CalculateDirectorySizeSafe(path, cancellationToken), category, owner, reason, risk));
    }

    private long CalculateDirectorySizeSafe(string dirPath, CancellationToken cancellationToken)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dirPath, "*", SizeEnumerationOptions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("OrphanScan", "Size", dirPath, ex.GetType().Name);
        }

        return total;
    }

    private T? SafeGet<T>(Func<T?> getter, string what) where T : class
    {
        try
        {
            return getter();
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("OrphanScan", what, string.Empty, ex.GetType().Name);
            return null;
        }
    }

    private static string FormatDate(DateTime utc) => utc.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
}
