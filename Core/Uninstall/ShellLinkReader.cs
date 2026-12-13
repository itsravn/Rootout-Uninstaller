using System.Text;

namespace Rootout.Core.Uninstall;

/// <summary>
/// .lnk kısayol dosyasından hedef yolu COM kullanmadan okur ([MS-SHLLINK] ikili biçimi).
/// Yalnızca LinkInfo içindeki yerel yol (LocalBasePath + CommonPathSuffix) ve yoksa RELATIVE_PATH kullanılır.
/// MSI "reklamlı" kısayollarında hedef yol yoktur; bu durumda null döner.
/// </summary>
public static class ShellLinkReader
{
    private const int HeaderSize = 0x4C;
    private const uint HasLinkTargetIdList = 0x01;
    private const uint HasLinkInfo = 0x02;
    private const uint HasName = 0x04;
    private const uint HasRelativePath = 0x08;
    private const uint IsUnicode = 0x80;
    private const uint VolumeIdAndLocalBasePath = 0x01;

    private static readonly Guid LinkClsid = new("00021401-0000-0000-C000-000000000046");

    /// <summary>Kısayol dosyasını okur. Okunamazsa / hedef yoksa null.</summary>
    public static string? TryGetTargetPath(string lnkPath)
    {
        try
        {
            var info = new FileInfo(lnkPath);
            if (!info.Exists || info.Length > 1024 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            var target = TryParseTargetPath(File.ReadAllBytes(lnkPath));
            if (string.IsNullOrWhiteSpace(target))
            {
                return null;
            }

            // RELATIVE_PATH kısayolun bulunduğu klasöre göredir.
            return Path.IsPathFullyQualified(target)
                ? target
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(lnkPath) ?? string.Empty, target));
        }
        catch
        {
            return null;
        }
    }

    public static string? TryParseTargetPath(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize || ReadUInt32(data, 0) != HeaderSize)
        {
            return null;
        }

        if (new Guid(data.Slice(4, 16)) != LinkClsid)
        {
            return null;
        }

        var flags = ReadUInt32(data, 0x14);
        var pos = HeaderSize;

        if ((flags & HasLinkTargetIdList) != 0)
        {
            if (pos + 2 > data.Length)
            {
                return null;
            }

            pos += 2 + ReadUInt16(data, pos);
        }

        string? localPath = null;
        if ((flags & HasLinkInfo) != 0)
        {
            if (pos + 0x1C > data.Length)
            {
                return null;
            }

            var linkInfoStart = pos;
            var linkInfoSize = (int)ReadUInt32(data, linkInfoStart);
            var linkInfoHeaderSize = (int)ReadUInt32(data, linkInfoStart + 4);
            var linkInfoFlags = ReadUInt32(data, linkInfoStart + 8);
            if (linkInfoSize < 0x1C || linkInfoStart + linkInfoSize > data.Length)
            {
                return null;
            }

            var linkInfo = data.Slice(linkInfoStart, linkInfoSize);
            if ((linkInfoFlags & VolumeIdAndLocalBasePath) != 0)
            {
                string? basePath;
                string? suffix;
                if (linkInfoHeaderSize >= 0x24)
                {
                    basePath = ReadUnicodeZ(linkInfo, (int)ReadUInt32(linkInfo, 0x1C));
                    suffix = ReadUnicodeZ(linkInfo, (int)ReadUInt32(linkInfo, 0x20));
                }
                else
                {
                    basePath = ReadAnsiZ(linkInfo, (int)ReadUInt32(linkInfo, 0x10));
                    suffix = ReadAnsiZ(linkInfo, (int)ReadUInt32(linkInfo, 0x18));
                }

                if (!string.IsNullOrEmpty(basePath))
                {
                    localPath = string.IsNullOrEmpty(suffix) ? basePath : basePath + suffix;
                }
            }

            pos = linkInfoStart + linkInfoSize;
        }

        if (!string.IsNullOrEmpty(localPath))
        {
            return localPath;
        }

        // StringData: NAME_STRING, RELATIVE_PATH, ... (her biri: karakter sayısı + karakterler)
        var unicode = (flags & IsUnicode) != 0;
        if ((flags & HasName) != 0)
        {
            if (!SkipStringData(data, ref pos, unicode))
            {
                return null;
            }
        }

        if ((flags & HasRelativePath) != 0)
        {
            return ReadStringData(data, ref pos, unicode);
        }

        return null;
    }

    private static bool SkipStringData(ReadOnlySpan<byte> data, ref int pos, bool unicode)
        => ReadStringData(data, ref pos, unicode) is not null;

    private static string? ReadStringData(ReadOnlySpan<byte> data, ref int pos, bool unicode)
    {
        if (pos + 2 > data.Length)
        {
            return null;
        }

        var count = ReadUInt16(data, pos);
        pos += 2;
        var byteCount = unicode ? count * 2 : count;
        if (pos + byteCount > data.Length)
        {
            return null;
        }

        var text = unicode
            ? Encoding.Unicode.GetString(data.Slice(pos, byteCount))
            : Encoding.Latin1.GetString(data.Slice(pos, byteCount));
        pos += byteCount;
        return text;
    }

    private static string? ReadUnicodeZ(ReadOnlySpan<byte> data, int offset)
    {
        if (offset <= 0 || offset >= data.Length)
        {
            return null;
        }

        var end = offset;
        while (end + 1 < data.Length && (data[end] != 0 || data[end + 1] != 0))
        {
            end += 2;
        }

        return Encoding.Unicode.GetString(data[offset..end]);
    }

    private static string? ReadAnsiZ(ReadOnlySpan<byte> data, int offset)
    {
        if (offset <= 0 || offset >= data.Length)
        {
            return null;
        }

        var end = data[offset..].IndexOf((byte)0);
        var slice = end < 0 ? data[offset..] : data.Slice(offset, end);
        return Encoding.Latin1.GetString(slice);
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset)
        => (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset)
        => (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
}
