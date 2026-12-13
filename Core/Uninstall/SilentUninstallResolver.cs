using System.Text;
using System.Text.RegularExpressions;
using Rootout.Core.Programs;

namespace Rootout.Core.Uninstall;

/// <summary>Kaldırıcının hangi kurulum teknolojisiyle yapıldığı (sessiz anahtarı seçmek için).</summary>
public enum InstallerTechnology
{
    Unknown,

    /// <summary>Kayıt defterinde QuietUninstallString vardı; olduğu gibi kullanıldı.</summary>
    QuietUninstallString,
    Msi,
    Nsis,
    InnoSetup
}

/// <summary>Çalıştırılacak kaldırıcı komutu.</summary>
/// <param name="IsSilent">true ise kaldırıcı arayüz göstermeden (veya yalnızca ilerleme çubuğuyla) çalışır.</param>
public sealed record UninstallLaunchPlan(
    string FileName,
    string Arguments,
    bool IsMsi,
    bool IsSilent,
    InstallerTechnology Technology);

/// <summary>
/// Bilinen kaldırıcılar için sessiz çalıştırma komutunu üretir:
/// QuietUninstallString (varsa) → MSI (/X{GUID} /qn veya /passive) → Inno Setup (/VERYSILENT) → NSIS (/S _?=klasör).
/// Teknoloji anlaşılamazsa normal (arayüzlü) UninstallString kullanılır.
/// </summary>
public static partial class SilentUninstallResolver
{
    private const int SniffBytes = 4 * 1024 * 1024;

    /// <param name="preferSilent">false ise her zaman normal UninstallString kullanılır.</param>
    /// <param name="isElevated">
    /// MSI için: yönetici süreçte tamamen sessiz (/qn); değilse /passive (yalnızca ilerleme çubuğu) kullanılır,
    /// çünkü /qn yükseltme (UAC) istemini de bastırır ve makine geneli kurulumlarda kaldırma 1625/1603 ile başarısız olur.
    /// </param>
    /// <param name="sniffer">Test için: .exe dosyasının teknolojisini tahmin eden işlev (varsayılan: dosya içeriğine bakar).</param>
    public static UninstallLaunchPlan? Resolve(
        InstalledProgram program,
        bool preferSilent,
        bool isElevated = false,
        Func<string, InstallerTechnology>? sniffer = null)
    {
        var normal = UninstallCommandParser.Parse(program.UninstallString);

        if (preferSilent && !string.IsNullOrWhiteSpace(program.QuietUninstallString))
        {
            var quiet = UninstallCommandParser.Parse(program.QuietUninstallString);
            if (quiet is not null)
            {
                return new UninstallLaunchPlan(quiet.FileName, quiet.Arguments, quiet.IsMsi, true, InstallerTechnology.QuietUninstallString);
            }
        }

        if (normal is null)
        {
            return null;
        }

        if (!preferSilent)
        {
            return ToNormalPlan(normal);
        }

        if (normal.IsMsi)
        {
            return BuildMsiPlan(normal, isElevated);
        }

        var technology = DetectExeTechnology(normal.FileName, sniffer ?? SniffExecutable);
        return technology switch
        {
            InstallerTechnology.InnoSetup => new UninstallLaunchPlan(
                normal.FileName,
                AppendArguments(StripSwitches(normal.Arguments, InnoSwitchRegex()), "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"),
                false,
                true,
                InstallerTechnology.InnoSetup),
            InstallerTechnology.Nsis => BuildNsisPlan(normal),
            _ => ToNormalPlan(normal)
        };
    }

    /// <summary>Dosya adına (unins000.exe = Inno Setup) ve gerekirse dosya içeriğine bakarak teknolojiyi tahmin eder.</summary>
    public static InstallerTechnology DetectExeTechnology(string fileName, Func<string, InstallerTechnology> sniffer)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return InstallerTechnology.Unknown;
        }

        if (InnoUninstallerNameRegex().IsMatch(fileName.Split('\\', '/')[^1]))
        {
            return InstallerTechnology.InnoSetup;
        }

        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return InstallerTechnology.Unknown;
        }

        try
        {
            return sniffer(fileName);
        }
        catch
        {
            return InstallerTechnology.Unknown;
        }
    }

    /// <summary>
    /// .exe içeriğinin başında NSIS ("Nullsoft") veya Inno Setup imzası arar. NSIS kaldırıcılarının gömülü manifest'i
    /// "Nullsoft.NSIS.exehead" adını taşır; Inno Setup kaldırıcıları "Inno Setup" metnini içerir.
    /// </summary>
    public static InstallerTechnology SniffExecutable(string path)
    {
        if (!File.Exists(path))
        {
            return InstallerTechnology.Unknown;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = (int)Math.Min(stream.Length, SniffBytes);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = stream.Read(buffer, read, length - read);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        return SniffBytesForTechnology(buffer.AsSpan(0, read));
    }

    public static InstallerTechnology SniffBytesForTechnology(ReadOnlySpan<byte> content)
    {
        if (content.IndexOf("Nullsoft"u8) >= 0 || content.IndexOf("NSIS Error"u8) >= 0)
        {
            return InstallerTechnology.Nsis;
        }

        if (content.IndexOf("Inno Setup"u8) >= 0)
        {
            return InstallerTechnology.InnoSetup;
        }

        return InstallerTechnology.Unknown;
    }

    private static UninstallLaunchPlan ToNormalPlan(ParsedUninstallCommand parsed)
        => new(parsed.FileName, parsed.Arguments, parsed.IsMsi, false, parsed.IsMsi ? InstallerTechnology.Msi : InstallerTechnology.Unknown);

    private static UninstallLaunchPlan BuildMsiPlan(ParsedUninstallCommand parsed, bool isElevated)
    {
        var uiSwitch = isElevated ? "/qn" : "/passive";
        var productCode = ProductCodeRegex().Match(parsed.Arguments);
        var arguments = productCode.Success
            ? $"/X{productCode.Value} {uiSwitch} /norestart"
            : AppendArguments(StripSwitches(parsed.Arguments, MsiUiSwitchRegex()), $"{uiSwitch} /norestart");
        return new UninstallLaunchPlan(parsed.FileName, arguments, true, true, InstallerTechnology.Msi);
    }

    /// <summary>
    /// NSIS: /S sessiz çalıştırır. Kaldırıcı normalde kendini geçici klasöre kopyalayıp hemen çıkar; "_?=klasör"
    /// bunu engeller ve süreç kaldırma bitince sonlanır (toplu kaldırmada sıradaki programa geçmeden beklemek için).
    /// Bu durumda kaldırıcı dosyası ve kurulum klasörü yerinde kalır; ardından yapılan kalıntı taraması onları bulur.
    /// "_?=" en sonda ve tırnaksız olmalıdır (NSIS kuralı).
    /// </summary>
    private static UninstallLaunchPlan BuildNsisPlan(ParsedUninstallCommand parsed)
    {
        var arguments = StripSwitches(parsed.Arguments, NsisSwitchRegex());
        var directory = Path.IsPathFullyQualified(parsed.FileName) ? Path.GetDirectoryName(parsed.FileName) : null;
        var tail = string.IsNullOrWhiteSpace(directory) ? "/S" : $"/S _?={directory}";
        return new UninstallLaunchPlan(parsed.FileName, AppendArguments(arguments, tail), false, true, InstallerTechnology.Nsis);
    }

    private static string StripSwitches(string arguments, Regex regex)
        => string.IsNullOrWhiteSpace(arguments) ? string.Empty : MultiSpaceRegex().Replace(regex.Replace(arguments, " "), " ").Trim();

    private static string AppendArguments(string existing, string addition)
    {
        var builder = new StringBuilder(existing?.Trim() ?? string.Empty);
        if (builder.Length > 0)
        {
            builder.Append(' ');
        }

        builder.Append(addition);
        return builder.ToString();
    }

    [GeneratedRegex(@"^unins\d{3}\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InnoUninstallerNameRegex();

    [GeneratedRegex(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}")]
    private static partial Regex ProductCodeRegex();

    [GeneratedRegex(@"(?<=^|\s)[/-](q[nbrf]?[+!-]*|quiet|passive|norestart)(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex MsiUiSwitchRegex();

    [GeneratedRegex(@"(?<=^|\s)/(VERYSILENT|SILENT|SUPPRESSMSGBOXES|NORESTART)(?=\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex InnoSwitchRegex();

    [GeneratedRegex(@"(?<=^|\s)(/S|_\?=.*$)(?=\s|$)")]
    private static partial Regex NsisSwitchRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();
}
