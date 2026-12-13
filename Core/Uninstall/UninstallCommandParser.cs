using System.Text.RegularExpressions;

namespace Rootout.Core.Uninstall;

public sealed record ParsedUninstallCommand(string FileName, string Arguments, bool IsMsi);

public static partial class UninstallCommandParser
{
    private static readonly string[] ExecutableExtensions = [".exe", ".msi", ".bat", ".cmd", ".com"];

    public static ParsedUninstallCommand? Parse(string? uninstallString)
    {
        if (string.IsNullOrWhiteSpace(uninstallString))
        {
            return null;
        }

        var raw = Environment.ExpandEnvironmentVariables(uninstallString.Trim());
        string fileName;
        string arguments;

        if (raw.StartsWith('"'))
        {
            var closingQuote = raw.IndexOf('"', 1);
            if (closingQuote > 1)
            {
                fileName = raw[1..closingQuote].Trim();
                arguments = raw[(closingQuote + 1)..].Trim();
            }
            else
            {
                fileName = raw.Trim('"').Trim();
                arguments = string.Empty;
            }
        }
        else
        {
            // Tırnaksız yolda .exe/.msi/.bat/.cmd uzantısını bul (boşluklu klasör yolları dahil).
            var splitIndex = FindUnquotedExecutableEnd(raw);
            if (splitIndex > 0)
            {
                fileName = raw[..splitIndex].Trim();
                arguments = raw[splitIndex..].Trim();
            }
            else
            {
                var firstSpace = raw.IndexOf(' ');
                if (firstSpace > 0)
                {
                    fileName = raw[..firstSpace].Trim();
                    arguments = raw[(firstSpace + 1)..].Trim();
                }
                else
                {
                    fileName = raw;
                    arguments = string.Empty;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var isMsi = IsMsiExec(fileName);
        if (isMsi && !string.IsNullOrWhiteSpace(arguments))
        {
            // MSI kayıtlarında /I{GUID} veya -I{GUID} kaldırma yerine değiştirme açabilir; /X ile değiştir.
            arguments = MsiInstallFlagRegex().Replace(arguments, "$1/X$2");
        }

        return new ParsedUninstallCommand(fileName, arguments, isMsi);
    }

    private static int FindUnquotedExecutableEnd(string raw)
    {
        foreach (var ext in ExecutableExtensions)
        {
            var idx = raw.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                var end = idx + ext.Length;
                if (end == raw.Length || char.IsWhiteSpace(raw[end]))
                {
                    return end;
                }

                idx = raw.IndexOf(ext, end, StringComparison.OrdinalIgnoreCase);
            }
        }

        return -1;
    }

    private static bool IsMsiExec(string fileName)
    {
        var name = Path.GetFileName(fileName);
        return string.Equals(name, "msiexec.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "msiexec", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"(^|\s)[/-][Ii](\s*\{[0-9A-Fa-f-]+\})")]
    private static partial Regex MsiInstallFlagRegex();
}
