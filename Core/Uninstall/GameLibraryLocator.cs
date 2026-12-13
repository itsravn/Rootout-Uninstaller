using System.Text.Json;
using System.Text.RegularExpressions;
using Rootout.Core.Cleanup;
using Rootout.Core.Programs;

namespace Rootout.Core.Uninstall;

/// <summary>Steam kütüphanesindeki bir appmanifest_*.acf kaydı.</summary>
public sealed record SteamAppManifest(string AppId, string Name, string InstallDir, string SteamAppsPath)
{
    public string InstallPath => Path.Combine(SteamAppsPath, "common", InstallDir);
}

/// <summary>Epic veya GOG gibi bir başlatıcının bildirdiği yüklü oyun.</summary>
public sealed record LauncherGameInstall(string Launcher, string DisplayName, string InstallLocation);

/// <summary>
/// Oyun başlatıcılarının (Steam, Epic Games, GOG Galaxy) kütüphane klasörlerini ve yüklü oyun kayıtlarını bulur.
///
/// Kaynaklar (bu bilgisayarda DOĞRULANMADI, yaygın varsayılanlardır):
/// - Steam: HKCU\Software\Valve\Steam "SteamPath" veya HKLM\SOFTWARE\(WOW6432Node\)Valve\Steam "InstallPath";
///   kütüphaneler &lt;Steam&gt;\steamapps\libraryfolders.vdf (eski sürümde config\libraryfolders.vdf) içindeki "path" değerleri;
///   yüklü oyunlar her kütüphanedeki steamapps\appmanifest_&lt;id&gt;.acf dosyaları.
/// - Epic: %ProgramData%\Epic\EpicGamesLauncher\Data\Manifests\*.item (JSON, "InstallLocation" / "DisplayName").
/// - GOG: HKLM\SOFTWARE\WOW6432Node\GOG.com\Games\&lt;id&gt; "path" / "gameName".
/// </summary>
public sealed partial class GameLibraryLocator
{
    private readonly IRegistryReader? _registry;
    private readonly string? _steamPathOverride;
    private readonly string? _epicManifestsDirOverride;
    private readonly ICleanupLogger _logger;

    public GameLibraryLocator(
        IRegistryReader? registry = null,
        string? steamPathOverride = null,
        string? epicManifestsDirOverride = null,
        ICleanupLogger? logger = null)
    {
        _logger = logger ?? NullCleanupLogger.Instance;
        _steamPathOverride = steamPathOverride;
        _epicManifestsDirOverride = epicManifestsDirOverride;

        if (registry is not null)
        {
            _registry = registry;
        }
        else if (OperatingSystem.IsWindows())
        {
            _registry = new WindowsRegistryReader(_logger);
        }
    }

    /// <summary>Taranacak oyun kütüphanesi kökleri (Steam "common", Epic ve GOG oyun klasörleri).</summary>
    public IReadOnlyList<LeftoverRoot> GetLibraryRoots()
    {
        var roots = new List<LeftoverRoot>();
        foreach (var steamApps in GetSteamAppsFolders())
        {
            // steamapps: shadercache\<id>, workshop\content\<id> gibi kimlik klasörleri için (yeniden başlatmadan sonra geri yükleme dahil)
            roots.Add(new LeftoverRoot(steamApps, LeftoverLocation.GameLibrary));

            var common = Path.Combine(steamApps, "common");
            if (Directory.Exists(common))
            {
                roots.Add(new LeftoverRoot(common, LeftoverLocation.GameLibrary));
            }
        }

        roots.AddRange(GetEpicLibraryRoots().Select(r => new LeftoverRoot(r, LeftoverLocation.GameLibrary)));
        roots.AddRange(GetGogLibraryRoots().Select(r => new LeftoverRoot(r, LeftoverLocation.GameLibrary)));
        return roots;
    }

    // ---------------- Steam ----------------

    public string? FindSteamInstallPath()
    {
        if (!string.IsNullOrWhiteSpace(_steamPathOverride))
        {
            return Directory.Exists(_steamPathOverride) ? _steamPathOverride : null;
        }

        var candidates = new List<string?>
        {
            ReadString(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, @"Software\Valve\Steam", "SteamPath"),
            ReadString(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath"),
            ReadString(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, @"SOFTWARE\Valve\Steam", "InstallPath")
        };

        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var path = ProgramParsingHelpers.NormalizeDirectoryPath(raw.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>Tüm Steam kütüphanelerinin "steamapps" klasörleri (ana Steam klasörü dahil).</summary>
    public IReadOnlyList<string> GetSteamAppsFolders()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string libraryRoot)
        {
            var steamApps = Path.Combine(ProgramParsingHelpers.NormalizeDirectoryPath(libraryRoot), "steamapps");
            if (Directory.Exists(steamApps) && seen.Add(steamApps))
            {
                result.Add(steamApps);
            }
        }

        string? steamPath;
        try
        {
            steamPath = FindSteamInstallPath();
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("GameLibrary", "SteamPath", "Steam", ex.GetType().Name);
            return result;
        }

        if (steamPath is null)
        {
            return result;
        }

        Add(steamPath);

        foreach (var vdfPath in new[]
                 {
                     Path.Combine(steamPath, "steamapps", "libraryfolders.vdf"),
                     Path.Combine(steamPath, "config", "libraryfolders.vdf")
                 })
        {
            try
            {
                if (!File.Exists(vdfPath))
                {
                    continue;
                }

                foreach (var library in ParseLibraryFoldersVdf(File.ReadAllText(vdfPath)))
                {
                    Add(library);
                }
            }
            catch (Exception ex)
            {
                _logger.LogSkipped("GameLibrary", "LibraryFolders", vdfPath, ex.GetType().Name);
            }
        }

        return result;
    }

    /// <summary>
    /// Bir kütüphanedeki appmanifest kayıtları. Okunamayan bir kütüphane için null döner
    /// (çağıran bu durumda o kütüphanede "sahipsiz klasör" tespiti yapmamalıdır).
    /// </summary>
    public IReadOnlyList<SteamAppManifest>? TryGetSteamManifests(string steamAppsPath)
    {
        var list = new List<SteamAppManifest>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(steamAppsPath, "appmanifest_*.acf"))
            {
                var values = ParseAcfTopLevel(File.ReadAllText(file));
                values.TryGetValue("appid", out var appId);
                values.TryGetValue("name", out var name);
                values.TryGetValue("installdir", out var installDir);

                if (string.IsNullOrWhiteSpace(appId))
                {
                    appId = Path.GetFileNameWithoutExtension(file)["appmanifest_".Length..];
                }

                if (!string.IsNullOrWhiteSpace(installDir))
                {
                    list.Add(new SteamAppManifest(appId, name ?? installDir, installDir, steamAppsPath));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("GameLibrary", "SteamManifests", steamAppsPath, ex.GetType().Name);
            return null;
        }

        return list;
    }

    /// <summary>Kaldırılan program bir Steam oyunuysa uygulama kimliğini döndürür ("Steam App 12345" veya steam://uninstall/12345).</summary>
    public static string? TryGetSteamAppId(InstalledProgram program)
    {
        var fromKey = SteamAppKeyRegex().Match(program.RegistryKeyName ?? string.Empty);
        if (fromKey.Success)
        {
            return fromKey.Groups[1].Value;
        }

        var fromUninstall = SteamUninstallUrlRegex().Match(program.UninstallString ?? string.Empty);
        return fromUninstall.Success ? fromUninstall.Groups[1].Value : null;
    }

    public static IReadOnlyList<string> ParseLibraryFoldersVdf(string text)
    {
        var list = new List<string>();
        foreach (Match match in VdfPathRegex().Matches(text ?? string.Empty))
        {
            var value = UnescapeVdf(match.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(value))
            {
                list.Add(value);
            }
        }

        return list;
    }

    /// <summary>ACF/VDF dosyasındaki "anahtar" "değer" çiftlerini (ilk geçen değer kazanır) okur.</summary>
    public static Dictionary<string, string> ParseAcfTopLevel(string text)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in VdfKeyValueRegex().Matches(text ?? string.Empty))
        {
            var key = match.Groups[1].Value;
            if (!dict.ContainsKey(key))
            {
                dict[key] = UnescapeVdf(match.Groups[2].Value);
            }
        }

        return dict;
    }

    private static string UnescapeVdf(string raw) => raw.Replace(@"\\", @"\").Replace("\\\"", "\"");

    // ---------------- Epic ----------------

    /// <summary>Epic manifest klasörü bulunamazsa null (Epic yüklü değil ya da okunamadı).</summary>
    public IReadOnlyList<LauncherGameInstall>? TryGetEpicInstalls()
    {
        var dir = _epicManifestsDirOverride;
        if (string.IsNullOrWhiteSpace(dir))
        {
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(programData))
            {
                return null;
            }

            dir = Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
        }

        if (!Directory.Exists(dir))
        {
            return null;
        }

        var list = new List<LauncherGameInstall>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.item"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    var location = root.TryGetProperty("InstallLocation", out var loc) ? loc.GetString() : null;
                    var name = root.TryGetProperty("DisplayName", out var dn) ? dn.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(location))
                    {
                        list.Add(new LauncherGameInstall("Epic Games", name ?? Path.GetFileName(location), ProgramParsingHelpers.NormalizeDirectoryPath(location)));
                    }
                }
                catch (Exception ex)
                {
                    // Bozuk tek bir manifest varsa listeyi eksik bırakmak "sahipsiz" yanlış pozitifi doğurur: tümden vazgeç.
                    _logger.LogSkipped("GameLibrary", "EpicManifest", file, ex.GetType().Name);
                    return null;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("GameLibrary", "EpicManifests", dir, ex.GetType().Name);
            return null;
        }

        return list;
    }

    public IReadOnlyList<string> GetEpicLibraryRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installs = TryGetEpicInstalls();
        if (installs is not null)
        {
            foreach (var install in installs)
            {
                var parent = Path.GetDirectoryName(install.InstallLocation);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                {
                    roots.Add(parent.TrimEnd(Path.DirectorySeparatorChar));
                }
            }
        }

        if (string.IsNullOrWhiteSpace(_epicManifestsDirOverride))
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                var defaultRoot = Path.Combine(programFiles, "Epic Games");
                if (Directory.Exists(defaultRoot))
                {
                    roots.Add(defaultRoot);
                }
            }
        }

        return roots.ToList();
    }

    // ---------------- GOG ----------------

    /// <summary>GOG kayıt anahtarı yoksa null.</summary>
    public IReadOnlyList<LauncherGameInstall>? TryGetGogInstalls()
    {
        if (_registry is null)
        {
            return null;
        }

        const string gamesKey = @"SOFTWARE\GOG.com\Games";
        IReadOnlyList<string> ids;
        try
        {
            ids = _registry.GetSubKeyNames(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, gamesKey);
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("GameLibrary", "GogRegistry", gamesKey, ex.GetType().Name);
            return null;
        }

        if (ids.Count == 0)
        {
            return null;
        }

        var list = new List<LauncherGameInstall>();
        foreach (var id in ids)
        {
            var path = ReadString(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, $@"{gamesKey}\{id}", "path");
            var name = ReadString(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, $@"{gamesKey}\{id}", "gameName");
            if (!string.IsNullOrWhiteSpace(path))
            {
                list.Add(new LauncherGameInstall("GOG", name ?? Path.GetFileName(path), ProgramParsingHelpers.NormalizeDirectoryPath(path)));
            }
        }

        return list;
    }

    public IReadOnlyList<string> GetGogLibraryRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installs = TryGetGogInstalls();
        if (installs is not null)
        {
            foreach (var install in installs)
            {
                var parent = Path.GetDirectoryName(install.InstallLocation);
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                {
                    roots.Add(parent.TrimEnd(Path.DirectorySeparatorChar));
                }
            }
        }

        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (_registry is not null && !string.IsNullOrWhiteSpace(programFilesX86))
        {
            var defaultRoot = Path.Combine(programFilesX86, "GOG Galaxy", "Games");
            if (Directory.Exists(defaultRoot))
            {
                roots.Add(defaultRoot);
            }
        }

        return roots.ToList();
    }

    private string? ReadString(RegistryHiveKind hive, RegistryViewKind view, string path, string valueName)
    {
        if (_registry is null)
        {
            return null;
        }

        try
        {
            return _registry.GetValue(hive, view, path, valueName) as string;
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("GameLibrary", "Registry", $"{path}@{valueName}", ex.GetType().Name);
            return null;
        }
    }

    [GeneratedRegex(@"^Steam App (\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SteamAppKeyRegex();

    [GeneratedRegex(@"steam://uninstall/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SteamUninstallUrlRegex();

    [GeneratedRegex(@"""path""\s+""((?:[^""\\]|\\.)*)""", RegexOptions.IgnoreCase)]
    private static partial Regex VdfPathRegex();

    [GeneratedRegex(@"""([^""]+)""[ \t]+""((?:[^""\\]|\\.)*)""")]
    private static partial Regex VdfKeyValueRegex();
}
