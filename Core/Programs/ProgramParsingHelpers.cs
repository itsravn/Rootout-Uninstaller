using System.Globalization;
using System.Text;

namespace Rootout.Core.Programs;

public static class ProgramParsingHelpers
{
    public static string DecodeRot13(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                sb.Append((char)(((ch - 'A' + 13) % 26) + 'A'));
            }
            else if (ch is >= 'a' and <= 'z')
            {
                sb.Append((char)(((ch - 'a' + 13) % 26) + 'a'));
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    public static bool TryParseFileTimeUtc(byte[]? data, int offset, out DateTime utcTime)
    {
        utcTime = default;

        if (data is null || offset < 0 || data.Length < offset + 8)
        {
            return false;
        }

        var raw = BitConverter.ToInt64(data, offset);
        if (raw <= 0)
        {
            return false;
        }

        try
        {
            var dt = DateTime.FromFileTimeUtc(raw);
            // 1980 öncesi veya uzak gelecek tarihleri geçersiz/boş kayıt sayılır.
            if (dt.Year < 1980 || dt.Year > 2100)
            {
                return false;
            }

            utcTime = dt;
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public static DateTime? ParseInstallDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (DateTime.TryParseExact(trimmed, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return dt;
        }

        return null;
    }

    public static string NormalizeExecutablePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var text = Environment.ExpandEnvironmentVariables(rawPath.Trim());

        if (text.StartsWith('"'))
        {
            var endQuote = text.IndexOf('"', 1);
            if (endQuote > 1)
            {
                text = text[1..endQuote];
            }
            else
            {
                text = text.Trim('"');
            }
        }
        else
        {
            // DisplayIcon "C:\Path\app.exe,0" gibi son ek içerebilir.
            var commaIndex = text.LastIndexOf(',');
            if (commaIndex > 0 && int.TryParse(text[(commaIndex + 1)..].Trim(), out _))
            {
                text = text[..commaIndex];
            }
        }

        text = text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(text).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return text.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public static string NormalizeDirectoryPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var text = Environment.ExpandEnvironmentVariables(rawPath.Trim()).Trim('"').Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(text).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return text.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
