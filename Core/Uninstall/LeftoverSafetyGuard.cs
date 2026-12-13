using System.Text.RegularExpressions;
using Rootout.Core.Cleanup;

namespace Rootout.Core.Uninstall;

public sealed partial class LeftoverSafetyGuard
{
    public const string AllowedRegistryRoot = @"HKCU\Software";

    private static readonly HashSet<string> BlacklistedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "program files", "program files (x86)", "programdata",
        "microsoft", "onedrive", "desktop", "documents", "downloads",
        "pictures", "music", "videos", "masaüstü", "belgeler", "indirilenler",
        "resimler", "müzik", "videolar", "appdata", "roaming", "local", "locallow",
        "programs", "program", "common", "shared", "data", "cache", "temp", "logs",
        "config", "settings", "system", "files", "users", "user", "default", "public",
        "store", "update", "updates", "installer", "setup", "backup", "backups",
        "packages", "runtime", "driver", "drivers", "tools", "utils", "media",
        "games", "apps", "client", "server", "service", "helper", "crash", "reports",
        "classes", "policies", "cbauninstaller", "rootout",
        // Program Files / ProgramData / Belgeler / oyun kütüphanelerindeki ortak klasörler
        "common files", "windowsapps", "modifiablewindowsapps", "internet explorer", "reference assemblies",
        "dotnet", "package cache", "msbuild", "uninstall information", "usoshared", "usoprivate", "ssh",
        "my games", "saved games", "my music", "my pictures", "my videos", "custom office templates",
        "steam", "steamapps", "steamlibrary", "steamworks shared", "shadercache", "workshop", "downloading",
        "epic games", "launcher", "gog galaxy", "gog games", "games library", "redist", "redistributables",
        "desktop.ini", "start menu", "templates", "fonts", "assembly", "sourcemods", "compatdata", "music",
        "content", "downloads", "depotcache"
    };

    private readonly IReadOnlyList<string> _allowedFileRoots;
    private readonly IReadOnlyList<LeftoverRoot> _roots;
    private readonly HashSet<string> _protectedPaths;
    private readonly IReadOnlyList<string> _protectedPrefixes;
    private readonly string _windowsDirectory;

    // Programa özgü kanıtla (InstallLocation, Steam uygulama kimliği) tek tek izin verilen yollar.
    // Yalnızca o yolun kendisi (ve silme/yedekleme sırasında içeriği) izinlidir; kardeşleri değil.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _exactAllowedPaths =
        new(StringComparer.OrdinalIgnoreCase);

    // Zorla kaldırmada tek tek izin verilen "Programlar" kayıtları (…\CurrentVersion\Uninstall\<anahtar>).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _exactAllowedRegistryKeys =
        new(StringComparer.OrdinalIgnoreCase);

    // Zorla kaldırmada tek tek izin verilen kısayollar (.lnk/.url; yalnızca Başlat menüsü ve masaüstü altında).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _exactAllowedShortcuts =
        new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<string> _shortcutRoots = NormalizeRoots(GetDefaultShortcutRoots());

    public LeftoverSafetyGuard(IEnumerable<string>? allowedFileRoots = null)
        : this(allowedFileRoots?.Select(r => new LeftoverRoot(r, LeftoverLocation.UserAppData)) ?? GetDefaultRoots())
    {
    }

    public LeftoverSafetyGuard(IEnumerable<LeftoverRoot> roots)
    {
        _windowsDirectory = SafeNormalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows));

        var cleaned = new List<LeftoverRoot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (root is null || string.IsNullOrWhiteSpace(root.Path))
            {
                continue;
            }

            string normalized;
            try
            {
                normalized = NormalizePath(root.Path);
            }
            catch
            {
                continue;
            }

            // Sürücü kökü ve Windows klasörü (ve altı) asla kök olamaz.
            var driveRoot = Path.GetPathRoot(normalized)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(normalized) || string.Equals(normalized, driveRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsSameOrInside(normalized, _windowsDirectory))
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                cleaned.Add(new LeftoverRoot(normalized, root.Location));
            }
        }

        _roots = cleaned;
        _allowedFileRoots = cleaned.Select(r => r.Path).ToList();
        _protectedPaths = BuildProtectedPaths(_allowedFileRoots);
        _protectedPrefixes = GetProtectedAncestorPrefixes().ToList();
    }

    /// <summary>
    /// Sıkı mod (yönetici yardımcı sürecinde açılır): izinli kökün ÜSTÜNDEKİLER dahil, sürücü kökünden hedefe kadar
    /// hiçbir klasör yeniden ayrıştırma noktası (junction/symlink) olamaz. Kullanıcının yazabildiği bir üst klasörün
    /// junction ile değiştirilip yönetici yetkisiyle başka bir yerin sildirilmesini engeller.
    /// </summary>
    public bool StrictReparseChecks { get; set; }

    public IReadOnlyList<string> AllowedFileRoots => _allowedFileRoots;

    public IReadOnlyList<LeftoverRoot> Roots => _roots;

    /// <summary>Kısayol aranabilecek kökler (Başlat menüsü programları ve masaüstü; kullanıcı + ortak).</summary>
    public IReadOnlyList<string> ShortcutRoots => _shortcutRoots;

    /// <summary>Kısayol köklerini değiştirir (testler için). Kökler normalize edilir; sürücü kökü ve Windows klasörü atlanır.</summary>
    public LeftoverSafetyGuard WithShortcutRoots(IEnumerable<string> roots)
    {
        _shortcutRoots = NormalizeRoots(roots)
            .Where(r => !string.IsNullOrEmpty(_windowsDirectory) ? !IsSameOrInside(r, _windowsDirectory) : true)
            .ToList();
        return this;
    }

    public static List<string> GetDefaultShortcutRoots()
    {
        var list = new List<string>();

        void Add(Environment.SpecialFolder folder)
        {
            var path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(path))
            {
                list.Add(path);
            }
        }

        Add(Environment.SpecialFolder.Programs);
        Add(Environment.SpecialFolder.CommonPrograms);
        Add(Environment.SpecialFolder.DesktopDirectory);
        Add(Environment.SpecialFolder.CommonDesktopDirectory);
        return list;
    }

    /// <summary>
    /// Yol, bir programın "Programlar ve Özellikler" kaydı mı? Yalnızca şu biçim kabul edilir:
    /// HKLM|HKCU\SOFTWARE\[WOW6432Node\]Microsoft\Windows\CurrentVersion\Uninstall\&lt;tek anahtar&gt;.
    /// </summary>
    public static bool IsUninstallEntryKey(string? fullKeyPath)
    {
        if (string.IsNullOrWhiteSpace(fullKeyPath))
        {
            return false;
        }

        var match = UninstallEntryRegex().Match(fullKeyPath.Trim());
        if (!match.Success)
        {
            return false;
        }

        var leaf = match.Groups["leaf"].Value.Trim();
        return leaf.Length > 0 && leaf != "." && leaf != ".." && !leaf.Contains("..", StringComparison.Ordinal);
    }

    /// <summary>Zorla kaldırma için tek bir Uninstall kaydını silinebilir yapar. Biçim uymuyorsa false.</summary>
    public bool AllowUninstallEntry(string? fullKeyPath)
    {
        if (!IsUninstallEntryKey(fullKeyPath))
        {
            return false;
        }

        _exactAllowedRegistryKeys[fullKeyPath!.Trim().TrimEnd('\\')] = 0;
        return true;
    }

    /// <summary>
    /// Yol bir kısayol mu (.lnk/.url) ve Başlat menüsü / masaüstü köklerinden birinin KESİNLİKLE altında mı?
    /// Kısayolun kendisi yeniden ayrıştırma noktası olamaz.
    /// </summary>
    public bool IsShortcutPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = NormalizePath(path);
        }
        catch
        {
            return false;
        }

        var ext = Path.GetExtension(normalized);
        if (!string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".url", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!_shortcutRoots.Any(root => IsStrictlyInside(normalized, root)))
        {
            return false;
        }

        return !HasReparsePointInChain(normalized);
    }

    /// <summary>
    /// Yolun kendisi veya sürücü köküne kadar VAR OLAN üst klasörlerinden biri yeniden ayrıştırma noktası mı?
    /// Var olmayan klasörler atlanır (geri yüklemede üst klasör silinmiş olabilir). Okunamayan öğe: true (temkinli).
    /// </summary>
    public static bool HasReparsePointInChain(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        string current;
        try
        {
            current = NormalizePath(path);
        }
        catch
        {
            return true;
        }

        var driveRoot = Path.GetPathRoot(current)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) ?? string.Empty;
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, driveRoot, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }
                }
            }
            catch
            {
                return true;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent))
            {
                break;
            }

            current = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return false;
    }

    /// <summary>
    /// Geri yüklemede hedef yol kabul edilir mi? Normal kurallar; ek olarak kısayollar ve manifest'te kurulum
    /// klasörü / oyun kütüphanesi olarak kaydedilmiş klasörler (yeni oturumda tek tek izin kaydı olmasa da,
    /// yapısal denetimden geçerse). Paylaşılan izin listesi DEĞİŞMEZ. Geri yükleme hiçbir şeyin üzerine yazmaz;
    /// yine de hedefe giden yolda junction/symlink olamaz.
    /// </summary>
    public bool IsRestorableTarget(string? path, LeftoverKind kind, LeftoverLocation? location = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (kind == LeftoverKind.RegistryKey)
        {
            return IsAllowedRegistryKey(path) || IsUninstallEntryKey(path);
        }

        var allowed = IsAllowedFileSystemPath(path) ||
                      (kind == LeftoverKind.File && location is null or LeftoverLocation.Shortcut && IsShortcutPath(path)) ||
                      (kind == LeftoverKind.Folder &&
                       location is LeftoverLocation.InstallFolder or LeftoverLocation.GameLibrary &&
                       IsAcceptableExactPath(path));

        return allowed && !HasReparsePointInChain(path);
    }

    /// <summary>Zorla kaldırma için tek bir kısayolu silinebilir yapar.</summary>
    public bool AllowShortcut(string? path)
    {
        if (!IsShortcutPath(path))
        {
            return false;
        }

        _exactAllowedShortcuts[NormalizePath(path!)] = 0;
        return true;
    }

    /// <summary>
    /// Varsayılan kökler: kullanıcı AppData klasörleri + Program Files, ProgramData, Belgeler (My Games, Saved Games)
    /// ve bulunabilen oyun kütüphaneleri (Steam/Epic/GOG).
    /// Not: Program Files / ProgramData altındaki silmeler yönetici yetkisi gerektirebilir; yetki yoksa öğe atlanıp sayılır.
    /// </summary>
    public static List<LeftoverRoot> GetDefaultRoots(GameLibraryLocator? gameLibraries = null)
    {
        var roots = GetDefaultFileRoots()
            .Select(r => new LeftoverRoot(r, LeftoverLocation.UserAppData))
            .ToList();

        void Add(string? path, LeftoverLocation location)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                roots.Add(new LeftoverRoot(path, location));
            }
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), LeftoverLocation.ProgramFiles);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), LeftoverLocation.ProgramFiles);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), LeftoverLocation.ProgramData);

        foreach (var documentRoot in GetDefaultDocumentRoots())
        {
            Add(documentRoot, LeftoverLocation.Documents);
        }

        try
        {
            var locator = gameLibraries ?? new GameLibraryLocator();
            roots.AddRange(locator.GetLibraryRoots());
        }
        catch
        {
            // Oyun kütüphanesi bulunamazsa yalnızca diğer köklerle devam edilir.
        }

        return roots;
    }

    /// <summary>Belgeler, Belgeler\My Games ve Saved Games klasörleri.</summary>
    public static List<string> GetDefaultDocumentRoots()
    {
        var list = new List<string>();
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(documents))
        {
            list.Add(documents);
            list.Add(Path.Combine(documents, "My Games"));
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            list.Add(Path.Combine(userProfile, "Saved Games"));
        }

        return list;
    }

    /// <summary>Verilen yolun hangi kök türünde olduğunu döndürür (en derin eşleşen kök).</summary>
    public LeftoverLocation? GetLocation(string path)
    {
        string normalized;
        try
        {
            normalized = NormalizePath(path);
        }
        catch
        {
            return null;
        }

        LeftoverRoot? best = null;
        foreach (var root in _roots)
        {
            if (IsSameOrInside(normalized, root.Path) && (best is null || root.Path.Length > best.Path.Length))
            {
                best = root;
            }
        }

        return best?.Location;
    }

    /// <summary>
    /// Programa özgü bir kanıtla bulunan tek bir yolu (ör. kayıt defterindeki InstallLocation veya Steam
    /// uygulama kimliğiyle adlandırılmış klasör) izinli yapar. Yapısal güvenlik kontrollerinden geçemezse false döner.
    /// </summary>
    public bool AllowExactPath(string? path)
    {
        if (!IsAcceptableExactPath(path))
        {
            return false;
        }

        _exactAllowedPaths[NormalizePath(path!)] = 0;
        return true;
    }

    /// <summary>
    /// Bir yolun "tek tek izin verilebilir" olup olmadığını yalnızca yapısal olarak denetler (varlığına bakmaz).
    /// Sürücü kökü, Windows klasörü, korumalı klasörler, korumalı bir klasörü veya izinli bir kökü İÇEREN yollar,
    /// Microsoft/OneDrive segmentleri ve kara listedeki adlar reddedilir.
    /// </summary>
    public bool IsAcceptableExactPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = NormalizePath(path);
        }
        catch
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(normalized))
        {
            return false;
        }

        var driveRoot = Path.GetPathRoot(normalized)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(normalized) || string.Equals(normalized, driveRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(_windowsDirectory) && IsSameOrInside(normalized, _windowsDirectory))
        {
            return false;
        }

        // Korumalı bir klasörün kendisi veya onu içeren bir üst klasör olamaz (ör. InstallLocation = C:\Users\ad).
        foreach (var protectedPath in _protectedPaths.Concat(_protectedPrefixes).Concat(_allowedFileRoots))
        {
            if (IsSameOrInside(protectedPath, normalized))
            {
                return false;
            }
        }

        if (HasForbiddenSegment(normalized))
        {
            return false;
        }

        var leaf = Path.GetFileName(normalized);
        if (!IsCandidateNameAllowed(leaf) && !IsNumericId(leaf))
        {
            return false;
        }

        // Korumalı bir atanın altındaysa, o bölgeyi açan izinli bir kökün altında da olmalı.
        if (IsUnderUnopenedProtectedPrefix(normalized))
        {
            return false;
        }

        return true;
    }

    public static List<string> GetDefaultFileRoots()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(appData)) roots.Add(appData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            roots.Add(localAppData);
            roots.Add(Path.Combine(localAppData, "Programs"));
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            roots.Add(Path.Combine(userProfile, "AppData", "LocalLow"));
        }

        return roots;
    }

    public bool IsCandidateNameAllowed(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();
        if (trimmed.Length <= 3)
        {
            return false;
        }

        // "Windows Defender", "Windows NT", "WindowsPowerShell" gibi sistem klasörleri
        if (trimmed.StartsWith("windows", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !BlacklistedNames.Contains(trimmed);
    }

    public bool IsAllowedFileSystemPath(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = NormalizePath(candidatePath);
        }
        catch
        {
            return false;
        }

        // Sürücü kökü asla izinli değil (C:\ vb.)
        var pathRoot = Path.GetPathRoot(normalized)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(normalized, pathRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Korumalı yolların kendisi veya alt/üst ihlalleri
        if (_protectedPaths.Contains(normalized))
        {
            return false;
        }

        // Windows klasörü ve altı hiçbir koşulda izinli değil.
        if (!string.IsNullOrEmpty(_windowsDirectory) && IsSameOrInside(normalized, _windowsDirectory))
        {
            return false;
        }

        // Zorla kaldırmada tek tek izin verilmiş kısayol (Başlat menüsü / masaüstü).
        if (_exactAllowedShortcuts.ContainsKey(normalized))
        {
            return IsShortcutPath(normalized);
        }

        // Programa özgü kanıtla tek tek izin verilmiş yol (ör. D:\Oyunlar\X kurulum klasörü).
        if (_exactAllowedPaths.ContainsKey(normalized))
        {
            if (!IsAcceptableExactPath(normalized))
            {
                return false;
            }

            // Kurulum klasörü izinli köklerin dışında olabilir (D:\Oyunlar\X): sürücü kökünden itibaren hiçbir
            // üst klasör junction/symlink olamaz.
            return !HasReparsePointInChain(normalized);
        }

        // Korumalı sistem klasörlerinin altındaysa (Program Files, ProgramData, Belgeler, OneDrive, Desktop vb.) reddet;
        // ancak o bölge açıkça izinli bir kökle açılmışsa (ör. kök = Program Files) kökün ALTINDAKİ adaylar izinlidir.
        if (IsUnderUnopenedProtectedPrefix(normalized))
        {
            return false;
        }

        // Herhangi bir segmenti "Microsoft" veya "OneDrive" ise reddet
        if (HasForbiddenSegment(normalized))
        {
            return false;
        }

        // Aday adı kara listede veya 3 karakterden kısa/eşitse reddet (Steam uygulama kimliği klasörleri hariç)
        var leafName = Path.GetFileName(normalized);
        if (!IsCandidateNameAllowed(leafName) && !IsSteamAppIdFolder(normalized))
        {
            return false;
        }

        // En az bir tanımlı kökün KESİNLİKLE altında olmalı (kökün kendisi ve path traversal dahil değil, ReparsePoint yok)
        var insideAllowedRoot = false;
        foreach (var root in _allowedFileRoots)
        {
            if (CleanupCategory.IsPathSafelyInsideRoot(normalized, root))
            {
                insideAllowedRoot = true;
                break;
            }
        }

        if (!insideAllowedRoot)
        {
            return false;
        }

        // Adayın kendisi ReparsePoint ise reddet
        try
        {
            if (File.Exists(normalized) || Directory.Exists(normalized))
            {
                var attrs = File.GetAttributes(normalized);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }
        }
        catch
        {
            return false;
        }

        if (StrictReparseChecks && HasReparsePointInChain(normalized))
        {
            return false;
        }

        return true;
    }

    public bool IsAllowedRegistryKey(string? fullKeyPath)
    {
        if (string.IsNullOrWhiteSpace(fullKeyPath))
        {
            return false;
        }

        var normalized = fullKeyPath.Trim().TrimEnd('\\');

        // Zorla kaldırmada tek tek izin verilen Uninstall kaydı (HKLM olabilir; yetki yoksa silme atlanır).
        if (_exactAllowedRegistryKeys.ContainsKey(normalized) && IsUninstallEntryKey(normalized))
        {
            return true;
        }

        // Yalnızca HKCU\Software\ altındaki anahtarlar (HKCU\Software kökünün kendisi ve HKLM yasak)
        var allowedPrefix = AllowedRegistryRoot + "\\";
        if (!normalized.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var relative = normalized[allowedPrefix.Length..];
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        // HKCU\Software\Microsoft ve HKCU\Software\Classes (ve altları) yasak
        if (string.Equals(segments[0], "Microsoft", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(segments[0], "Classes", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(segments[0], "Policies", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var leafName = segments[^1];
        return IsCandidateNameAllowed(leafName);
    }

    private bool IsUnderUnopenedProtectedPrefix(string normalized)
    {
        foreach (var protectedPrefix in _protectedPrefixes)
        {
            if (!IsSameOrInside(normalized, protectedPrefix))
            {
                continue;
            }

            // Bu korumalı bölgeyi açan (kendisi veya altı olan) bir izinli kökün KESİNLİKLE altında mı?
            var opened = _allowedFileRoots.Any(root =>
                IsSameOrInside(root, protectedPrefix) && IsStrictlyInside(normalized, root));
            if (!opened)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasForbiddenSegment(string normalized)
    {
        var segments = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s =>
            string.Equals(s, "Microsoft", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s, "OneDrive", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s, "WindowsApps", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>steamapps\shadercache\&lt;id&gt;, steamapps\workshop\content\&lt;id&gt; veya workshop\downloads\&lt;id&gt;.</summary>
    private static bool IsSteamAppIdFolder(string normalized)
    {
        var segments = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3 || !IsNumericId(segments[^1]))
        {
            return false;
        }

        if (string.Equals(segments[^2], "shadercache", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(segments[^3], "steamapps", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return segments.Length >= 4 &&
               (string.Equals(segments[^2], "content", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segments[^2], "downloads", StringComparison.OrdinalIgnoreCase)) &&
               string.Equals(segments[^3], "workshop", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(segments[^4], "steamapps", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNumericId(string? name)
        => !string.IsNullOrEmpty(name) && name.Length <= 12 && name.All(char.IsAsciiDigit);

    private static bool IsSameOrInside(string path, string folder)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(folder))
        {
            return false;
        }

        return string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) || IsStrictlyInside(path, folder);
    }

    private static bool IsStrictlyInside(string path, string folder)
        => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string SafeNormalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return NormalizePath(path);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static HashSet<string> BuildProtectedPaths(IEnumerable<string> allowedRoots)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                try { set.Add(NormalizePath(p)); } catch { }
            }
        }

        foreach (var r in allowedRoots) Add(r);

        Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Add(Path.Combine(userProfile, "Downloads"));
            Add(Path.Combine(userProfile, "OneDrive"));
            Add(Path.Combine(userProfile, "AppData"));
            Add(Path.Combine(userProfile, "AppData", "LocalLow"));
        }

        Add(Environment.GetEnvironmentVariable("OneDrive"));
        Add(Environment.GetEnvironmentVariable("OneDriveConsumer"));
        Add(Environment.GetEnvironmentVariable("OneDriveCommercial"));

        return set;
    }

    private static IEnumerable<string> GetProtectedAncestorPrefixes()
    {
        var list = new List<string>();

        void Add(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                try { list.Add(NormalizePath(p)); } catch { }
            }
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Add(Path.Combine(userProfile, "Downloads"));
            Add(Path.Combine(userProfile, "OneDrive"));
        }

        Add(Environment.GetEnvironmentVariable("OneDrive"));
        Add(Environment.GetEnvironmentVariable("OneDriveConsumer"));
        Add(Environment.GetEnvironmentVariable("OneDriveCommercial"));

        return list;
    }

    private static List<string> NormalizeRoots(IEnumerable<string> roots)
    {
        var list = new List<string>();
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            try
            {
                var normalized = NormalizePath(root);
                var driveRoot = Path.GetPathRoot(normalized)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.IsNullOrEmpty(normalized) &&
                    !string.Equals(normalized, driveRoot, StringComparison.OrdinalIgnoreCase) &&
                    !list.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(normalized);
                }
            }
            catch
            {
            }
        }

        return list;
    }

    [GeneratedRegex(@"^(HKLM|HKCU)\\SOFTWARE\\(WOW6432Node\\)?Microsoft\\Windows\\CurrentVersion\\Uninstall\\(?<leaf>[^\\]+)\\?$", RegexOptions.IgnoreCase)]
    private static partial Regex UninstallEntryRegex();

    private static string NormalizePath(string path)
    {
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
