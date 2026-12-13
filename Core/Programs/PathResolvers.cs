using System.Runtime.InteropServices;

namespace Rootout.Core.Programs;

public sealed class DevicePathConverter
{
    private readonly IReadOnlyDictionary<string, string> _deviceToDriveMap;

    public DevicePathConverter(IReadOnlyDictionary<string, string>? deviceToDriveMap = null)
    {
        _deviceToDriveMap = deviceToDriveMap ?? BuildSystemDeviceMap();
    }

    public string ConvertToDrivePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        foreach (var (devicePrefix, driveLetter) in _deviceToDriveMap)
        {
            if (path.StartsWith(devicePrefix + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return driveLetter + path[devicePrefix.Length..];
            }

            if (string.Equals(path, devicePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return driveLetter;
            }
        }

        return path;
    }

    private static IReadOnlyDictionary<string, string> BuildSystemDeviceMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var drive in DriveInfo.GetDrives())
        {
            var driveName = drive.Name.TrimEnd('\\');
            if (driveName.Length != 2 || driveName[1] != ':')
            {
                continue;
            }

            var buffer = new char[1024];
            var len = QueryDosDevice(driveName, buffer, (uint)buffer.Length);
            if (len > 0)
            {
                var devicePath = new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(devicePath))
                {
                    map[devicePath.TrimEnd('\\')] = driveName;
                }
            }
        }

        return map;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string lpDeviceName, [Out] char[] lpTargetPath, uint ucchMax);
}

public sealed class KnownFolderResolver
{
    private readonly Func<Guid, string?> _resolver;

    public KnownFolderResolver(Func<Guid, string?>? resolver = null)
    {
        _resolver = resolver ?? ResolveWindowsKnownFolder;
    }

    public string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('{'))
        {
            return path;
        }

        var closeBrace = path.IndexOf('}');
        if (closeBrace <= 1)
        {
            return path;
        }

        var guidText = path[..(closeBrace + 1)];
        if (!Guid.TryParse(guidText, out var folderId))
        {
            return path;
        }

        var resolvedRoot = _resolver(folderId);
        if (string.IsNullOrWhiteSpace(resolvedRoot))
        {
            return path;
        }

        var remainder = path[(closeBrace + 1)..].TrimStart('\\', '/');
        return string.IsNullOrEmpty(remainder)
            ? resolvedRoot
            : Path.Combine(resolvedRoot, remainder);
    }

    private static string? ResolveWindowsKnownFolder(Guid folderId)
    {
        var hr = SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out var pszPath);
        if (hr != 0 || pszPath == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(pszPath);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pszPath);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}
