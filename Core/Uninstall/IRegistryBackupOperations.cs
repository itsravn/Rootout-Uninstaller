using System.Diagnostics;
using Microsoft.Win32;
using Rootout.Core.Cleanup;

namespace Rootout.Core.Uninstall;

public interface IRegistryBackupOperations
{
    bool KeyExists(string fullHkcuKeyPath);
    bool ExportKey(string fullHkcuKeyPath, string regFilePath);
    bool DeleteKey(string fullHkcuKeyPath);
    bool ImportKey(string regFilePath);
}

public sealed class WindowsRegistryBackupOperations : IRegistryBackupOperations
{
    private readonly ICleanupLogger _logger;

    public WindowsRegistryBackupOperations(ICleanupLogger? logger = null)
    {
        _logger = logger ?? new FileCleanupLogger();
    }

    public bool KeyExists(string fullHkcuKeyPath)
    {
        var parsed = ParseKeyPath(fullHkcuKeyPath);
        if (parsed is null)
        {
            return false;
        }

        try
        {
            using var baseKey = OpenBaseKey(parsed.Value.Hive);
            using var key = baseKey.OpenSubKey(parsed.Value.Relative, writable: false);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    public bool ExportKey(string fullHkcuKeyPath, string regFilePath)
    {
        var parsed = ParseKeyPath(fullHkcuKeyPath);
        if (parsed is null)
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(regFilePath)!);
            // HKLM yolları (WOW6432Node dahil) 64 bit görünümle, yazıldığı gibi dışa aktarılır.
            var view = parsed.Value.Hive == RegistryHive.LocalMachine ? " /reg:64" : string.Empty;
            var exitCode = RunRegExe($"export \"{fullHkcuKeyPath}\" \"{regFilePath}\" /y{view}");
            return exitCode == 0 && File.Exists(regFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Backup", "RegExport", fullHkcuKeyPath, ex.GetType().Name);
            return false;
        }
    }

    public bool DeleteKey(string fullHkcuKeyPath)
    {
        var parsed = ParseKeyPath(fullHkcuKeyPath);
        if (parsed is null)
        {
            return false;
        }

        try
        {
            // HKLM silme yönetici yetkisi ister; yetki yoksa hata günlüğe yazılır ve öğe atlanır.
            using var baseKey = OpenBaseKey(parsed.Value.Hive);
            baseKey.DeleteSubKeyTree(parsed.Value.Relative, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Backup", "RegDelete", fullHkcuKeyPath, ex.GetType().Name);
            return false;
        }
    }

    public bool ImportKey(string regFilePath)
    {
        if (!File.Exists(regFilePath))
        {
            return false;
        }

        try
        {
            var exitCode = RunRegExe($"import \"{regFilePath}\" /reg:64");
            return exitCode == 0;
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Restore", "RegImport", regFilePath, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>"HKCU\..." veya "HKLM\..." biçimindeki yolu kovan + göreli yol olarak ayırır.</summary>
    private static (RegistryHive Hive, string Relative)? ParseKeyPath(string fullKeyPath)
    {
        RegistryHive hive;
        if (fullKeyPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase))
        {
            hive = RegistryHive.CurrentUser;
        }
        else if (fullKeyPath.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase))
        {
            hive = RegistryHive.LocalMachine;
        }
        else
        {
            return null;
        }

        var relative = fullKeyPath[5..].Trim('\\');
        return string.IsNullOrWhiteSpace(relative) ? null : (hive, relative);
    }

    private static RegistryKey OpenBaseKey(RegistryHive hive) => RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

    private static int RunRegExe(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "reg.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var process = Process.Start(psi);
        if (process is null)
        {
            return -1;
        }

        process.WaitForExit(15_000);
        return process.HasExited ? process.ExitCode : -1;
    }
}
