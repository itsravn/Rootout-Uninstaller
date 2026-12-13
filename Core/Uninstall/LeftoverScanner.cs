using System.Text.RegularExpressions;
using Rootout.Core.Cleanup;
using Rootout.Core.Programs;

namespace Rootout.Core.Uninstall;

public sealed partial class LeftoverScanner
{
    private static readonly EnumerationOptions SizeEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private readonly IRegistryReader _registry;
    private readonly LeftoverSafetyGuard _guard;
    private readonly ICleanupLogger _logger;
    private readonly GameLibraryLocator? _gameLibraries;

    /// <param name="fileRoots">
    /// Verilirse yalnızca bu kökler (AppData türünde) taranır; verilmezse varsayılan kökler kullanılır:
    /// AppData, Program Files, ProgramData, Belgeler (My Games / Saved Games) ve oyun kütüphaneleri.
    /// </param>
    public LeftoverScanner(
        IRegistryReader? registry = null,
        IEnumerable<string>? fileRoots = null,
        ICleanupLogger? logger = null,
        GameLibraryLocator? gameLibraries = null)
    {
        _registry = registry ?? new WindowsRegistryReader();
        _logger = logger ?? new FileCleanupLogger();
        _gameLibraries = gameLibraries ?? (fileRoots is null ? new GameLibraryLocator(_registry, logger: _logger) : null);
        _guard = fileRoots is null
            ? new LeftoverSafetyGuard(LeftoverSafetyGuard.GetDefaultRoots(_gameLibraries))
            : new LeftoverSafetyGuard(fileRoots);
    }

    /// <summary>Hazır bir güvenlik denetçisini paylaşır (BackupService ile AYNI örnek kullanılmalı).</summary>
    public LeftoverScanner(
        LeftoverSafetyGuard guard,
        IRegistryReader? registry = null,
        GameLibraryLocator? gameLibraries = null,
        ICleanupLogger? logger = null)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _registry = registry ?? new WindowsRegistryReader();
        _logger = logger ?? new FileCleanupLogger();
        _gameLibraries = gameLibraries;
    }

    public LeftoverSafetyGuard SafetyGuard => _guard;

    public IReadOnlyList<LeftoverCandidate> Scan(InstalledProgram program, CancellationToken cancellationToken = default)
        => Scan(program, otherInstalledPrograms: null, cancellationToken);

    /// <param name="otherInstalledPrograms">
    /// Hâlâ yüklü olan diğer programlar. Bir aday klasör bunlardan birinin kurulum klasörünü içeriyorsa
    /// "Güvenli" yerine "Emin değilim" olarak işaretlenir (varsayılan olarak seçili gelmez).
    /// </param>
    public IReadOnlyList<LeftoverCandidate> Scan(
        InstalledProgram program,
        IEnumerable<InstalledProgram>? otherInstalledPrograms,
        CancellationToken cancellationToken = default)
    {
        var exactNames = BuildExactMatchTokens(program);
        var publisherName = NormalizeName(program.Publisher);
        var hasUsablePublisher = _guard.IsCandidateNameAllowed(publisherName);

        var candidates = new List<LeftoverCandidate>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) Programın kendi kayıtlı kurulum klasörü (InstallLocation / simge / kaldırıcı yolu): en güçlü kanıt.
        var installDirs = ScanInstallDirectories(program, exactNames, candidates, seenPaths, cancellationToken);

        // 2) Steam oyunları: uygulama kimliğiyle adlandırılmış shader önbelleği ve Workshop içerikleri.
        ScanSteamAppData(program, candidates, seenPaths, cancellationToken);

        // 3) Tanımlı köklerde ad eşleşmesi (AppData, Program Files, ProgramData, Belgeler, oyun kütüphaneleri).
        ScanFileSystem(exactNames, publisherName, hasUsablePublisher, candidates, seenPaths, cancellationToken);

        // 4) HKCU\Software
        ScanRegistry(exactNames, publisherName, hasUsablePublisher, candidates, seenPaths, cancellationToken);

        var ownInstallDir = ProgramParsingHelpers.NormalizeDirectoryPath(program.InstallLocation);
        if (string.IsNullOrWhiteSpace(ownInstallDir) && installDirs.Count > 0)
        {
            ownInstallDir = installDirs[0];
        }

        var otherProgramDirs = CollectProgramDirectories(otherInstalledPrograms, ownInstallDir);
        var owner = string.IsNullOrWhiteSpace(program.DisplayName) ? string.Empty : program.DisplayName.Trim();

        return candidates
            .Select(c => string.IsNullOrEmpty(c.Owner) ? c with { Owner = owner } : c)
            .Select(ApplyLocationRules)
            .Select(c => DowngradeIfSharedFolder(c, ownInstallDir, otherProgramDirs))
            .OrderBy(c => c.Risk)
            .ThenBy(c => c.Kind)
            .ThenBy(c => c.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void ScanFileSystem(
        IReadOnlyList<string> exactNames,
        string publisherName,
        bool hasUsablePublisher,
        List<LeftoverCandidate> candidates,
        HashSet<string> seenPaths,
        CancellationToken cancellationToken)
    {
        foreach (var rootInfo in _guard.Roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = rootInfo.Path;

            if (!Directory.Exists(root))
            {
                continue;
            }

            IEnumerable<string> childDirs;
            try
            {
                childDirs = Directory.EnumerateDirectories(root);
            }
            catch (Exception ex)
            {
                _logger.LogSkipped("LeftoverScan", "EnumerateDirectories", root, ex.GetType().Name);
                continue;
            }

            foreach (var dirPath in childDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var dirName = Path.GetFileName(dirPath);
                if (!_guard.IsAllowedFileSystemPath(dirPath))
                {
                    continue;
                }

                var directRisk = ClassifyName(dirName, exactNames);
                if (directRisk.HasValue)
                {
                    if (!seenPaths.Contains(dirPath))
                    {
                        AddCandidateIfNew(candidates, seenPaths, new LeftoverCandidate(
                            LeftoverKind.Folder,
                            dirPath,
                            CalculateDirectorySizeSafe(dirPath, cancellationToken),
                            directRisk.Value,
                            NameMatchNote(directRisk.Value),
                            Location: rootInfo.Location));
                    }

                    continue;
                }

                // Yayıncı klasörü kuralı: paylaşılan yayıncı klasörü kendisi aday olmaz, içindeki eşleşen alt klasöre bakılır.
                if (hasUsablePublisher && IsPublisherMatch(dirName, publisherName))
                {
                    ScanPublisherSubfolder(dirPath, rootInfo.Location, exactNames, candidates, seenPaths, cancellationToken);
                }
            }
        }
    }

    private void ScanPublisherSubfolder(
        string publisherDirPath,
        LeftoverLocation location,
        IReadOnlyList<string> exactNames,
        List<LeftoverCandidate> candidates,
        HashSet<string> seenPaths,
        CancellationToken cancellationToken)
    {
        List<string> allChildEntries;
        try
        {
            allChildEntries = Directory.EnumerateFileSystemEntries(publisherDirPath).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("LeftoverScan", "PublisherFolder", publisherDirPath, ex.GetType().Name);
            return;
        }

        var matchedChildren = new List<string>();
        foreach (var entry in allChildEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!Directory.Exists(entry) || !_guard.IsAllowedFileSystemPath(entry))
            {
                continue;
            }

            var childName = Path.GetFileName(entry);
            var risk = ClassifyName(childName, exactNames);
            if (risk.HasValue)
            {
                matchedChildren.Add(entry);
                if (!seenPaths.Contains(entry))
                {
                    AddCandidateIfNew(candidates, seenPaths, new LeftoverCandidate(
                        LeftoverKind.Folder,
                        entry,
                        CalculateDirectorySizeSafe(entry, cancellationToken),
                        risk.Value,
                        "Yayıncı klasörü içinde, adı programla eşleşiyor",
                        Location: location));
                }
            }
        }

        // Yayıncı klasörünün kendisi YALNIZCA eşleşen alt klasörler silindiğinde tamamen boş kalacaksa ayrı "boş klasör" adayı olur.
        if (matchedChildren.Count > 0 && matchedChildren.Count == allChildEntries.Count)
        {
            AddCandidateIfNew(candidates, seenPaths, new LeftoverCandidate(
                LeftoverKind.Folder,
                publisherDirPath,
                0,
                LeftoverRisk.Uncertain,
                "Alt klasör silinince boş kalacak yayıncı klasörü",
                Location: location));
        }
    }

    private void ScanRegistry(
        IReadOnlyList<string> exactNames,
        string publisherName,
        bool hasUsablePublisher,
        List<LeftoverCandidate> candidates,
        HashSet<string> seenPaths,
        CancellationToken cancellationToken)
    {
        const string softwarePath = "Software";
        var topSubKeys = _registry.GetSubKeyNames(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, softwarePath);

        foreach (var subKey in topSubKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fullKeyPath = $@"{LeftoverSafetyGuard.AllowedRegistryRoot}\{subKey}";
            if (!_guard.IsAllowedRegistryKey(fullKeyPath))
            {
                continue;
            }

            var directRisk = ClassifyName(subKey, exactNames);
            if (directRisk.HasValue)
            {
                AddCandidateIfNew(candidates, seenPaths, new LeftoverCandidate(
                    LeftoverKind.RegistryKey,
                    fullKeyPath,
                    0,
                    directRisk.Value,
                    NameMatchNote(directRisk.Value),
                    Location: LeftoverLocation.Registry));
                continue;
            }

            if (hasUsablePublisher && IsPublisherMatch(subKey, publisherName))
            {
                var relPath = $@"{softwarePath}\{subKey}";
                var childKeys = _registry.GetSubKeyNames(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, relPath);
                var matchedCount = 0;

                foreach (var childKey in childKeys)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var childFullPath = $@"{fullKeyPath}\{childKey}";
                    if (!_guard.IsAllowedRegistryKey(childFullPath))
                    {
                        continue;
                    }

                    var risk = ClassifyName(childKey, exactNames);
                    if (risk.HasValue)
                    {
                        matchedCount++;
                        AddCandidateIfNew(candidates, seenPaths, new LeftoverCandidate(
                            LeftoverKind.RegistryKey,
                            childFullPath,
                            0,
                            risk.Value,
                            "Yayıncı anahtarı içinde, adı programla eşleşiyor",
                            Location: LeftoverLocation.Registry));
                    }
                }

                // Yayıncı anahtarının kendisi yalnızca başka alt anahtar ve değer içermiyorsa boş kalacak aday olabilir.
                var ownValues = _registry.GetValueNames(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, relPath);
                if (matchedCount > 0 && matchedCount == childKeys.Count && ownValues.Count == 0)
                {
                    AddCandidateIfNew(candidates, seenPaths, new LeftoverCandidate(
                        LeftoverKind.RegistryKey,
                        fullKeyPath,
                        0,
                        LeftoverRisk.Uncertain,
                        "Alt anahtar silinince boş kalacak yayıncı anahtarı",
                        Location: LeftoverLocation.Registry));
                }
            }
        }
    }

    private List<string> ScanInstallDirectories(
        InstalledProgram program,
        IReadOnlyList<string> exactNames,
        List<LeftoverCandidate> candidates,
        HashSet<string> seenPaths,
        CancellationToken cancellationToken)
    {
        var found = new List<string>();
        foreach (var (dir, source) in GetInstallDirectoryCandidates(program, exactNames))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (seenPaths.Contains(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            if (!_guard.IsAllowedFileSystemPath(dir) && !_guard.AllowExactPath(dir))
            {
                _logger.LogSkipped("LeftoverScan", "InstallDirGuard", dir, "ProtectedOrBlacklisted");
                continue;
            }

            if (!_guard.IsAllowedFileSystemPath(dir))
            {
                continue;
            }

            var risk = LeftoverRisk.Safe;
            var note = source;

            // Programın ana dosyası hâlâ duruyorsa kaldırma tamamlanmamış olabilir: varsayılan seçili gelmesin.
            var mainExe = ProgramParsingHelpers.NormalizeExecutablePath(program.DisplayIcon);
            if (!string.IsNullOrWhiteSpace(mainExe) &&
                mainExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                mainExe.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(mainExe))
            {
                risk = LeftoverRisk.Uncertain;
                note = "Programın ana dosyası hâlâ duruyor; kaldırma tamamlanmamış olabilir";
            }

            var location = _guard.GetLocation(dir) is LeftoverLocation.GameLibrary or LeftoverLocation.Documents
                ? _guard.GetLocation(dir)!.Value
                : LeftoverLocation.InstallFolder;

            found.Add(dir);
            AddCandidateIfNew(candidates, seenPaths, new LeftoverCandidate(
                LeftoverKind.Folder,
                dir,
                CalculateDirectorySizeSafe(dir, cancellationToken),
                risk,
                note,
                Location: location));
        }

        return found;
    }

    /// <summary>
    /// Kurulum klasörü adayları: InstallLocation (doğrudan), yoksa simge (DisplayIcon) veya kaldırıcı (UninstallString)
    /// dosyasının klasörü; bu türetilmiş klasörler yalnızca adları programla eşleşiyorsa kullanılır.
    /// </summary>
    private IEnumerable<(string Dir, string Source)> GetInstallDirectoryCandidates(InstalledProgram program, IReadOnlyList<string> exactNames)
    {
        var installDir = ProgramParsingHelpers.NormalizeDirectoryPath(program.InstallLocation);
        if (!string.IsNullOrWhiteSpace(installDir))
        {
            yield return (installDir, "Programın kayıtlı kurulum klasörü (kaldırmadan sonra hâlâ duruyor)");
            yield break;
        }

        var derived = new List<string?>();
        var icon = ProgramParsingHelpers.NormalizeExecutablePath(program.DisplayIcon);
        if (!string.IsNullOrWhiteSpace(icon))
        {
            derived.Add(Path.GetDirectoryName(icon));
        }

        var uninstall = UninstallCommandParser.Parse(program.UninstallString);
        if (uninstall is not null && !uninstall.IsMsi && Path.IsPathFullyQualified(uninstall.FileName))
        {
            derived.Add(Path.GetDirectoryName(uninstall.FileName));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in derived)
        {
            var dir = ProgramParsingHelpers.NormalizeDirectoryPath(raw);
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            // Klasör adı (veya bir üstü, ör. ...\Uygulama\bin) programla eşleşmeli.
            for (var i = 0; i < 2 && !string.IsNullOrWhiteSpace(dir); i++)
            {
                if (ClassifyName(Path.GetFileName(dir), exactNames) is not null)
                {
                    if (seen.Add(dir))
                    {
                        yield return (dir, "Programın simge/kaldırıcı dosyasının bulunduğu klasör");
                    }

                    break;
                }

                dir = Path.GetDirectoryName(dir)?.TrimEnd(Path.DirectorySeparatorChar) ?? string.Empty;
            }
        }
    }

    private void ScanSteamAppData(
        InstalledProgram program,
        List<LeftoverCandidate> candidates,
        HashSet<string> seenPaths,
        CancellationToken cancellationToken)
    {
        if (_gameLibraries is null)
        {
            return;
        }

        var appId = GameLibraryLocator.TryGetSteamAppId(program);
        if (appId is null)
        {
            return;
        }

        IReadOnlyList<string> libraries;
        try
        {
            libraries = _gameLibraries.GetSteamAppsFolders();
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("LeftoverScan", "SteamLibraries", appId, ex.GetType().Name);
            return;
        }

        foreach (var steamApps in libraries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Oyun hâlâ bu kütüphanede yüklüyse (appmanifest duruyor) hiçbir şeye dokunma.
            if (File.Exists(Path.Combine(steamApps, $"appmanifest_{appId}.acf")))
            {
                continue;
            }

            var items = new (LeftoverKind Kind, string Path, string Note)[]
            {
                (LeftoverKind.Folder, Path.Combine(steamApps, "shadercache", appId), $"Steam gölgelendirici önbelleği (uygulama kimliği {appId})"),
                (LeftoverKind.Folder, Path.Combine(steamApps, "workshop", "content", appId), $"Steam Workshop içerikleri (uygulama kimliği {appId})"),
                (LeftoverKind.Folder, Path.Combine(steamApps, "workshop", "downloads", appId), $"Yarım kalmış Steam Workshop indirmesi (uygulama kimliği {appId})"),
                (LeftoverKind.File, Path.Combine(steamApps, "workshop", $"appworkshop_{appId}.acf"), $"Steam Workshop kaydı (uygulama kimliği {appId})")
            };

            foreach (var (kind, path, note) in items)
            {
                var exists = kind == LeftoverKind.Folder ? Directory.Exists(path) : File.Exists(path);
                if (!exists || seenPaths.Contains(path))
                {
                    continue;
                }

                if (!_guard.IsAllowedFileSystemPath(path) && !_guard.AllowExactPath(path))
                {
                    _logger.LogSkipped("LeftoverScan", "SteamAppDataGuard", path, "ProtectedOrBlacklisted");
                    continue;
                }

                long size = 0;
                if (kind == LeftoverKind.Folder)
                {
                    size = CalculateDirectorySizeSafe(path, cancellationToken);
                }
                else
                {
                    try { size = new FileInfo(path).Length; } catch { }
                }

                AddCandidateIfNew(candidates, seenPaths, new LeftoverCandidate(
                    kind,
                    path,
                    size,
                    LeftoverRisk.Safe,
                    note,
                    $"Steam · {program.DisplayName}",
                    LeftoverLocation.GameLibrary));
            }
        }
    }

    /// <summary>Belgeler klasöründeki adaylar kullanıcı verisi (oyun kayıtları vb.) içerebilir: asla varsayılan seçili gelmez.</summary>
    private static LeftoverCandidate ApplyLocationRules(LeftoverCandidate candidate)
    {
        if (candidate.Location == LeftoverLocation.Documents && candidate.Risk == LeftoverRisk.Safe)
        {
            return candidate with
            {
                Risk = LeftoverRisk.Uncertain,
                Note = AppendNote(candidate.Note, "Belgeler klasöründe: oyun kayıtları veya kişisel dosyalar olabilir")
            };
        }

        return candidate;
    }

    private static string AppendNote(string existing, string addition)
        => string.IsNullOrWhiteSpace(existing) ? addition : $"{existing}. {addition}";

    private static string NameMatchNote(LeftoverRisk risk) => risk == LeftoverRisk.Safe
        ? "Adı programın adıyla birebir eşleşiyor"
        : "Adı programın adını içeriyor (tam eşleşme değil)";

    private LeftoverRisk? ClassifyName(string candidateName, IReadOnlyList<string> exactNames)
    {
        var normalizedCandidate = NormalizeName(candidateName);
        if (!_guard.IsCandidateNameAllowed(normalizedCandidate))
        {
            return null;
        }

        foreach (var exact in exactNames)
        {
            if (string.Equals(normalizedCandidate, exact, StringComparison.OrdinalIgnoreCase))
            {
                return LeftoverRisk.Safe;
            }
        }

        foreach (var exact in exactNames)
        {
            if (normalizedCandidate.Contains(exact, StringComparison.OrdinalIgnoreCase))
            {
                return LeftoverRisk.Uncertain;
            }
        }

        return null;
    }

    private List<string> BuildExactMatchTokens(InstalledProgram program)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? raw)
        {
            var norm = NormalizeName(raw);
            if (_guard.IsCandidateNameAllowed(norm))
            {
                tokens.Add(norm);
            }
        }

        TryAdd(program.DisplayName);

        if (!string.IsNullOrWhiteSpace(program.InstallLocation))
        {
            var dirName = Path.GetFileName(ProgramParsingHelpers.NormalizeDirectoryPath(program.InstallLocation));
            TryAdd(dirName);
        }

        if (!string.IsNullOrWhiteSpace(program.RegistryKeyName) && !Guid.TryParse(program.RegistryKeyName, out _))
        {
            TryAdd(program.RegistryKeyName);
        }

        return tokens.ToList();
    }

    private static List<string> CollectProgramDirectories(IEnumerable<InstalledProgram>? programs, string ownInstallDir)
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (programs is null)
        {
            return [];
        }

        foreach (var other in programs)
        {
            var installDir = ProgramParsingHelpers.NormalizeDirectoryPath(other.InstallLocation);
            if (!string.IsNullOrWhiteSpace(installDir))
            {
                dirs.Add(installDir);
            }

            var iconPath = ProgramParsingHelpers.NormalizeExecutablePath(other.DisplayIcon);
            var iconDir = string.IsNullOrWhiteSpace(iconPath) ? null : Path.GetDirectoryName(iconPath);
            if (!string.IsNullOrWhiteSpace(iconDir))
            {
                dirs.Add(iconDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }

        // Aynı programın yinelenen kayıtları (ör. 32/64 bit) kendi klasörünü "başkasının" saymasın.
        if (!string.IsNullOrWhiteSpace(ownInstallDir))
        {
            dirs.Remove(ownInstallDir);
        }

        return dirs.ToList();
    }

    private static LeftoverCandidate DowngradeIfSharedFolder(
        LeftoverCandidate candidate,
        string ownInstallDir,
        IReadOnlyList<string> otherProgramDirs)
    {
        if (candidate.Kind != LeftoverKind.Folder || candidate.Risk != LeftoverRisk.Safe)
        {
            return candidate;
        }

        var folder = candidate.FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 1) Klasör hâlâ yüklü başka bir programın klasörünü içeriyor (ör. Programs\Python içinde Python312).
        if (otherProgramDirs.Any(d => IsSameOrInside(d, folder)))
        {
            return candidate with
            {
                Risk = LeftoverRisk.Uncertain,
                Note = AppendNote(candidate.Note, "Hâlâ yüklü başka bir programın klasörünü içeriyor")
            };
        }

        // 2) Programın kendi kurulum klasörü bu klasörün ALTINDA ve yanında başka klasörler de var:
        //    büyük olasılıkla birden çok sürümün paylaştığı ortak bir üst klasör.
        if (!string.IsNullOrWhiteSpace(ownInstallDir) &&
            IsStrictlyInside(ownInstallDir, folder) &&
            HasSiblingOutsidePath(folder, ownInstallDir))
        {
            return candidate with
            {
                Risk = LeftoverRisk.Uncertain,
                Note = AppendNote(candidate.Note, "Programın kendi klasörünün yanında başka klasörler de içeren ortak klasör")
            };
        }

        return candidate;
    }

    private static bool IsSameOrInside(string path, string folder)
        => string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || IsStrictlyInside(path, folder);

    private static bool IsStrictlyInside(string path, string folder)
        => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool HasSiblingOutsidePath(string folder, string innerPath)
    {
        // folder\A\B\... içinde, innerPath'in geçtiği "A" dışında bir alt klasör var mı?
        var relative = innerPath[(folder.Length + 1)..];
        var firstSegment = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        try
        {
            return Directory.EnumerateDirectories(folder)
                .Any(d => !string.Equals(Path.GetFileName(d), firstSegment, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // Okunamıyorsa temkinli davran.
            return true;
        }
    }

    private static bool IsPublisherMatch(string folderOrKeyName, string normalizedPublisher)
    {
        var normalized = NormalizeName(folderOrKeyName);
        return string.Equals(normalized, normalizedPublisher, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = raw.Trim();
        text = TrailingParenArchRegex().Replace(text, string.Empty).Trim();
        text = TrailingVersionRegex().Replace(text, string.Empty).Trim();
        text = TrailingCompanySuffixRegex().Replace(text, string.Empty).Trim();
        return text.Trim('-', '_', ' ');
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
                    var fi = new FileInfo(file);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        total += fi.Length;
                    }
                }
                catch
                {
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("LeftoverScan", "Size", dirPath, ex.GetType().Name);
        }

        return total;
    }

    private static void AddCandidateIfNew(
        List<LeftoverCandidate> list,
        HashSet<string> seenPaths,
        LeftoverCandidate candidate)
    {
        if (seenPaths.Add(candidate.FullPath))
        {
            list.Add(candidate);
        }
    }

    [GeneratedRegex(@"\s*\((?:64[\s-]?bit|32[\s-]?bit|x64|x86|user)\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingParenArchRegex();

    [GeneratedRegex(@"\s+(?:v|version|sürümü)?\s*\d+(?:\.\d+)*(?:\s+sürümü)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingVersionRegex();

    [GeneratedRegex(@",?\s+(?:Inc\.?|Ltd\.?|LLC|Corp\.?|Corporation|GmbH|Co\.?)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingCompanySuffixRegex();
}
