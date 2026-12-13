using System.Text.RegularExpressions;

namespace Rootout.Core.Programs;

/// <summary>Bir sabit diskin kökü ve görünen adı (örn. "D:\" ve "Oyunlar").</summary>
public sealed record DriveDescriptor(string Root, string Label);

/// <summary>Programlar sekmesindeki disk ve kategori filtreleri için saf yardımcılar.</summary>
public static partial class ProgramFilters
{
    public const int DefaultStaleDays = 90;

    // Windows Installer önbelleği ve paket önbelleği her zaman sistem diskindedir; programın gerçek diskini göstermez.
    private static readonly string[] MisleadingPathFragments =
    [
        @"\Windows\Installer\",
        @"\Package Cache\",
        @"\Windows\System32\",
        @"\Windows\SysWOW64\"
    ];

    /// <summary>
    /// Programın kurulu olduğu diskin kökünü ("C:\") döndürür. Önce InstallLocation, sonra DisplayIcon,
    /// en son UninstallString denenir. Belirlenemezse null.
    /// </summary>
    public static string? GetDriveRoot(InstalledProgram program)
    {
        var installRoot = TryGetDriveRoot(program.InstallLocation, allowSystemPaths: true);
        if (installRoot is not null)
        {
            return installRoot;
        }

        return TryGetDriveRoot(program.DisplayIcon, allowSystemPaths: false)
            ?? TryGetDriveRoot(program.UninstallString, allowSystemPaths: false);
    }

    internal static string? TryGetDriveRoot(string? raw, bool allowSystemPaths)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var path = raw.Trim().TrimStart('"').Trim();
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/'))
        {
            return null;
        }

        if (!allowSystemPaths &&
            MisleadingPathFragments.Any(f => path.Contains(f, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return char.ToUpperInvariant(path[0]) + @":\";
    }

    /// <summary>Windows'un kendi parçaları: güncellemeler, SDK'lar, WebView2, Edge, sağlık araçları vb.</summary>
    public static bool IsWindowsComponent(InstalledProgram program)
    {
        var name = program.DisplayName ?? string.Empty;
        if (WindowsUpdateNameRegex().IsMatch(name))
        {
            return true;
        }

        var isMicrosoft = (program.Publisher ?? string.Empty).Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
        return isMicrosoft && MicrosoftComponentNameRegex().IsMatch(name);
    }

    /// <summary>Çalışma zamanları (Visual C++, .NET, DirectX, Java) ve donanım sürücüleri.</summary>
    public static bool IsRuntimeOrDriver(InstalledProgram program)
    {
        return RuntimeOrDriverNameRegex().IsMatch(program.DisplayName ?? string.Empty);
    }

    /// <summary>Son kullanımı biliniyor ve <paramref name="days"/> günden eskiyse true.</summary>
    public static bool IsStale(InstalledProgram program, DateTime nowUtc, int days = DefaultStaleDays)
    {
        return program.LastUsed.HasValue && program.LastUsed.Value.ToUniversalTime() < nowUtc.AddDays(-days);
    }

    /// <summary>Hazır durumdaki sabit diskleri listeler. Erişilemeyen diskler sessizce atlanır.</summary>
    public static IReadOnlyList<DriveDescriptor> GetFixedDrives()
    {
        var result = new List<DriveDescriptor>();
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        foreach (var drive in drives)
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                {
                    continue;
                }

                result.Add(new DriveDescriptor(drive.RootDirectory.FullName.ToUpperInvariant(), drive.VolumeLabel ?? string.Empty));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Hazır olmayan veya izin vermeyen disk: atla.
            }
        }

        return result;
    }

    [GeneratedRegex(@"^(Security Update|Update|Hotfix|Service Pack)\b|\(KB\d+\)|\bKB\d{6,}\b", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsUpdateNameRegex();

    [GeneratedRegex(@"\bWindows\b|\bSDK\b|WebView2|Edge|Update Health|Health Tools|\bKits?\b|GameInput|Visual Studio Installer|Windows Desktop Runtime|Store", RegexOptions.IgnoreCase)]
    private static partial Regex MicrosoftComponentNameRegex();

    [GeneratedRegex(@"Redistributable|Runtime|\.NET\b|DirectX|vcredist|Visual C\+\+|Java\(TM\)|Java \d|\bDriver\b|Sürücü|Chipset|PhysX|Driver Package|\bJRE\b|\bJDK\b", RegexOptions.IgnoreCase)]
    private static partial Regex RuntimeOrDriverNameRegex();
}
