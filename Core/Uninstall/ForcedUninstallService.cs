using Rootout.Core.Cleanup;
using Rootout.Core.Programs;

namespace Rootout.Core.Uninstall;

/// <summary>Zorla kaldırmada silinecek öğelerin listesi (kullanıcı onaylamadan hiçbir şey silinmez).</summary>
/// <param name="Candidates">Uninstall kaydı, kurulum klasörü, kısayollar ve normal kalıntı taraması sonuçları.</param>
/// <param name="InstallDirectory">Programın kurulum klasörü (bulunabildiyse).</param>
/// <param name="UninstallEntryPath">Programlar listesindeki kaydın tam yolu (HKLM\… / HKCU\…).</param>
public sealed record ForcedUninstallPlan(
    InstalledProgram Program,
    IReadOnlyList<LeftoverCandidate> Candidates,
    string InstallDirectory,
    string UninstallEntryPath);

/// <summary>
/// Kaldırıcısı eksik veya bozuk programları kaldırıcı ÇALIŞTIRMADAN kaldırmak için silinecekleri belirler:
/// 1) "Programlar ve Özellikler" kaydı, 2) kurulum klasörü, 3) Başlat menüsü / masaüstü kısayolları,
/// 4) normal kalıntı taraması. Silme işlemi <see cref="BackupService"/> ile (yedek modu ve güvenlik denetçisi geçerli) yapılır.
/// Hizmetler, sürücüler, zamanlanmış görevler ve dosya ilişkilendirmeleri bu sürümde KALDIRILMAZ.
/// </summary>
public sealed class ForcedUninstallService
{
    private static readonly EnumerationOptions ShortcutEnumeration = new()
    {
        RecurseSubdirectories = true,
        MaxRecursionDepth = 3,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
    };

    private readonly LeftoverSafetyGuard _guard;
    private readonly Func<InstalledProgram, IEnumerable<InstalledProgram>, CancellationToken, IReadOnlyList<LeftoverCandidate>> _scan;
    private readonly ICleanupLogger _logger;
    private readonly Func<string, string?> _readShortcutTarget;

    public ForcedUninstallService(
        LeftoverSafetyGuard guard,
        LeftoverScanner scanner,
        ICleanupLogger? logger = null)
        : this(guard, (p, others, ct) => scanner.Scan(p, others, ct), logger)
    {
    }

    /// <param name="scan">Kalıntı taraması (test için değiştirilebilir).</param>
    /// <param name="readShortcutTarget">Kısayol hedefini okuyan işlev (varsayılan: <see cref="ShellLinkReader"/>).</param>
    public ForcedUninstallService(
        LeftoverSafetyGuard guard,
        Func<InstalledProgram, IEnumerable<InstalledProgram>, CancellationToken, IReadOnlyList<LeftoverCandidate>> scan,
        ICleanupLogger? logger = null,
        Func<string, string?>? readShortcutTarget = null)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _scan = scan ?? throw new ArgumentNullException(nameof(scan));
        _logger = logger ?? new FileCleanupLogger();
        _readShortcutTarget = readShortcutTarget ?? ShellLinkReader.TryGetTargetPath;
    }

    /// <summary>Kaldırıcı kaydı boş/çözümlenemiyor ya da kaldırıcı dosyası diskte yok mu?</summary>
    public static bool IsUninstallerMissing(InstalledProgram program)
    {
        var parsed = UninstallCommandParser.Parse(program.UninstallString)
                     ?? UninstallCommandParser.Parse(program.QuietUninstallString);
        return parsed is null || UninstallerRunner.IsUninstallerFileMissing(parsed.FileName);
    }

    /// <summary>
    /// Programın Uninstall kaydının tam yolu. HKLM'de 32 bit görünümle okunan kayıtlar fiziksel olarak
    /// SOFTWARE\WOW6432Node altındadır; HKCU\Software yönlendirilmez.
    /// </summary>
    public static string GetUninstallEntryFullPath(InstalledProgram program)
    {
        if (string.IsNullOrWhiteSpace(program.RegistryKeyPath))
        {
            return string.Empty;
        }

        var relative = program.RegistryKeyPath.Trim().Trim('\\');
        const string software = @"SOFTWARE\";
        if (program.RegistryHive == RegistryHiveKind.LocalMachine &&
            program.RegistryView == RegistryViewKind.Registry32 &&
            relative.StartsWith(software, StringComparison.OrdinalIgnoreCase) &&
            !relative.StartsWith(software + @"WOW6432Node\", StringComparison.OrdinalIgnoreCase))
        {
            relative = software + @"WOW6432Node\" + relative[software.Length..];
        }

        var hive = program.RegistryHive == RegistryHiveKind.CurrentUser ? "HKCU" : "HKLM";
        return $@"{hive}\{relative}";
    }

    public ForcedUninstallPlan BuildPlan(
        InstalledProgram program,
        IEnumerable<InstalledProgram>? otherInstalledPrograms,
        CancellationToken cancellationToken = default)
    {
        var others = (otherInstalledPrograms ?? []).Where(p => p != program).ToList();
        var owner = program.DisplayName?.Trim() ?? string.Empty;
        var result = new List<LeftoverCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(LeftoverCandidate candidate)
        {
            if (seen.Add(candidate.FullPath))
            {
                result.Add(candidate);
            }
        }

        // 1) Programlar listesindeki kayıt
        var entryPath = GetUninstallEntryFullPath(program);
        if (_guard.AllowUninstallEntry(entryPath))
        {
            Add(new LeftoverCandidate(
                LeftoverKind.RegistryKey,
                entryPath,
                0,
                LeftoverRisk.Safe,
                "Programlar listesindeki kaydı (kaldırılınca listeden çıkar)",
                owner,
                LeftoverLocation.UninstallEntry));
        }
        else
        {
            entryPath = string.Empty;
        }

        // 2) Normal kalıntı taraması (kurulum klasörü dahil)
        IReadOnlyList<LeftoverCandidate> scanned;
        try
        {
            scanned = _scan(program, others, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("ForcedUninstall", "Scan", program.DisplayName ?? string.Empty, ex.GetType().Name);
            scanned = [];
        }

        var installDir = ProgramParsingHelpers.NormalizeDirectoryPath(program.InstallLocation);
        if (string.IsNullOrWhiteSpace(installDir))
        {
            installDir = scanned.FirstOrDefault(c => c.Kind == LeftoverKind.Folder && c.Location == LeftoverLocation.InstallFolder)?.FullPath ?? string.Empty;
        }

        installDir = installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var sharedWithOthers = !string.IsNullOrWhiteSpace(installDir) && IsSharedWithOtherPrograms(installDir, others);

        // Kurulum klasörü önce; program hâlâ "yüklü" olduğu için tarayıcı onu "Emin değilim" sayar.
        // Zorla kaldırmada bu beklenen durumdur: başka bir programla paylaşılmıyorsa "Güvenli" yapılır.
        foreach (var candidate in scanned.Where(c => IsInstallFolder(c, installDir)))
        {
            Add(!sharedWithOthers && candidate.Risk == LeftoverRisk.Uncertain
                ? candidate with { Risk = LeftoverRisk.Safe, Note = "Programın kurulum klasörü (zorla kaldırma)" }
                : candidate);
        }

        // 3) Kısayollar
        foreach (var shortcut in FindShortcuts(program, installDir, cancellationToken))
        {
            Add(shortcut);
        }

        // 4) Diğer kalıntılar
        foreach (var candidate in scanned.Where(c => !IsInstallFolder(c, installDir)))
        {
            Add(candidate);
        }

        return new ForcedUninstallPlan(program, result, installDir, entryPath);
    }

    /// <summary>
    /// Başlat menüsü ve masaüstündeki kısayollar: hedefi kurulum klasörünün içindeyse "Güvenli"; hedef okunamıyor
    /// ama adı programla birebir eşleşiyorsa "Emin değilim". Hedefi başka yeri gösteren kısayollara dokunulmaz.
    /// </summary>
    public IReadOnlyList<LeftoverCandidate> FindShortcuts(InstalledProgram program, string? installDir, CancellationToken cancellationToken = default)
    {
        var list = new List<LeftoverCandidate>();
        var owner = program.DisplayName?.Trim() ?? string.Empty;
        var programName = LeftoverScanner.NormalizeName(program.DisplayName);
        var normalizedInstallDir = string.IsNullOrWhiteSpace(installDir)
            ? string.Empty
            : installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var canUseInstallDir = !string.IsNullOrEmpty(normalizedInstallDir) && _guard.IsAcceptableExactPath(normalizedInstallDir);

        foreach (var root in _guard.ShortcutRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.lnk", ShortcutEnumeration).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogSkipped("ForcedUninstall", "Shortcuts", root, ex.GetType().Name);
                continue;
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var target = _readShortcutTarget(file);
                LeftoverCandidate? candidate = null;
                if (!string.IsNullOrWhiteSpace(target))
                {
                    if (canUseInstallDir && IsSameOrInside(target.TrimEnd(Path.DirectorySeparatorChar), normalizedInstallDir))
                    {
                        candidate = new LeftoverCandidate(LeftoverKind.File, file, SafeLength(file), LeftoverRisk.Safe,
                            "Kısayolun hedefi programın kurulum klasöründe", owner, LeftoverLocation.Shortcut);
                    }
                }
                else if (!string.IsNullOrEmpty(programName) &&
                         _guard.IsCandidateNameAllowed(programName) &&
                         string.Equals(LeftoverScanner.NormalizeName(Path.GetFileNameWithoutExtension(file)), programName, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = new LeftoverCandidate(LeftoverKind.File, file, SafeLength(file), LeftoverRisk.Uncertain,
                        "Kısayolun adı programla eşleşiyor (hedefi okunamadı)", owner, LeftoverLocation.Shortcut);
                }

                if (candidate is not null && _guard.AllowShortcut(file))
                {
                    list.Add(candidate);
                }
            }
        }

        return list;
    }

    /// <summary>
    /// Silinen kısayolların Başlat menüsündeki klasörleri boş kaldıysa kaldırır (kısayol kökünün kendisi asla silinmez).
    /// Dönüş: kaldırılan klasör sayısı.
    /// </summary>
    public int RemoveEmptyShortcutFolders(IEnumerable<string> deletedShortcutPaths)
    {
        var removed = 0;
        var roots = _guard.ShortcutRoots;
        foreach (var path in deletedShortcutPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(dir))
            {
                var normalized = dir.TrimEnd(Path.DirectorySeparatorChar);
                if (!roots.Any(r => IsStrictlyInside(normalized, r)))
                {
                    break;
                }

                try
                {
                    var info = new DirectoryInfo(normalized);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        info.EnumerateFileSystemInfos().Any(e => !string.Equals(e.Name, "desktop.ini", StringComparison.OrdinalIgnoreCase)))
                    {
                        break;
                    }

                    foreach (var ini in info.EnumerateFiles("desktop.ini"))
                    {
                        ini.Attributes = FileAttributes.Normal;
                        ini.Delete();
                    }

                    info.Delete();
                    removed++;
                }
                catch (Exception ex)
                {
                    _logger.LogSkipped("ForcedUninstall", "EmptyShortcutFolder", normalized, ex.GetType().Name);
                    break;
                }

                dir = Path.GetDirectoryName(normalized);
            }
        }

        return removed;
    }

    private static bool IsInstallFolder(LeftoverCandidate candidate, string installDir)
        => candidate.Kind == LeftoverKind.Folder &&
           !string.IsNullOrEmpty(installDir) &&
           string.Equals(candidate.FullPath.TrimEnd(Path.DirectorySeparatorChar), installDir, StringComparison.OrdinalIgnoreCase);

    private static bool IsSharedWithOtherPrograms(string installDir, IEnumerable<InstalledProgram> others)
    {
        foreach (var other in others)
        {
            var otherDir = ProgramParsingHelpers.NormalizeDirectoryPath(other.InstallLocation)?.TrimEnd(Path.DirectorySeparatorChar);
            if (!string.IsNullOrWhiteSpace(otherDir) && (IsSameOrInside(otherDir, installDir) || IsSameOrInside(installDir, otherDir)))
            {
                return true;
            }
        }

        return false;
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsSameOrInside(string path, string folder)
        => string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || IsStrictlyInside(path, folder);

    private static bool IsStrictlyInside(string path, string folder)
        => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
