using System.Security;
using Microsoft.Win32;
using Rootout.Core.Cleanup;

namespace Rootout.Core.Programs;

public enum RegistryHiveKind
{
    LocalMachine,
    CurrentUser
}

public enum RegistryViewKind
{
    Registry64,
    Registry32
}

public interface IRegistryReader
{
    IReadOnlyList<string> GetSubKeyNames(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath);
    IReadOnlyList<string> GetValueNames(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath);
    object? GetValue(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath, string valueName);
}

public sealed class WindowsRegistryReader : IRegistryReader
{
    private readonly ICleanupLogger _logger;

    public WindowsRegistryReader(ICleanupLogger? logger = null)
    {
        _logger = logger ?? new FileCleanupLogger();
    }

    public IReadOnlyList<string> GetSubKeyNames(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath)
    {
        try
        {
            using var baseKey = OpenBaseKey(hive, view);
            using var subKey = baseKey.OpenSubKey(subKeyPath, writable: false);
            return subKey?.GetSubKeyNames() ?? [];
        }
        catch (Exception ex) when (IsSkippableRegistryException(ex))
        {
            _logger.LogSkipped("Registry", "GetSubKeyNames", $"{hive}\\{subKeyPath}", ex.GetType().Name);
            return [];
        }
    }

    public IReadOnlyList<string> GetValueNames(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath)
    {
        try
        {
            using var baseKey = OpenBaseKey(hive, view);
            using var subKey = baseKey.OpenSubKey(subKeyPath, writable: false);
            return subKey?.GetValueNames() ?? [];
        }
        catch (Exception ex) when (IsSkippableRegistryException(ex))
        {
            _logger.LogSkipped("Registry", "GetValueNames", $"{hive}\\{subKeyPath}", ex.GetType().Name);
            return [];
        }
    }

    public object? GetValue(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath, string valueName)
    {
        try
        {
            using var baseKey = OpenBaseKey(hive, view);
            using var subKey = baseKey.OpenSubKey(subKeyPath, writable: false);
            return subKey?.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        catch (Exception ex) when (IsSkippableRegistryException(ex))
        {
            _logger.LogSkipped("Registry", "GetValue", $"{hive}\\{subKeyPath}@{valueName}", ex.GetType().Name);
            return null;
        }
    }

    private static RegistryKey OpenBaseKey(RegistryHiveKind hive, RegistryViewKind view)
    {
        var winHive = hive == RegistryHiveKind.LocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        var winView = view == RegistryViewKind.Registry64 ? RegistryView.Registry64 : RegistryView.Registry32;
        return RegistryKey.OpenBaseKey(winHive, winView);
    }

    private static bool IsSkippableRegistryException(Exception ex)
    {
        return ex is SecurityException
            or UnauthorizedAccessException
            or IOException
            or ObjectDisposedException;
    }
}
