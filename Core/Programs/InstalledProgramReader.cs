namespace Rootout.Core.Programs;

public sealed class InstalledProgramReader
{
    private const string UninstallPath64 = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string UninstallPath32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    private static readonly (RegistryHiveKind Hive, RegistryViewKind View, string Path)[] UninstallSources =
    [
        (RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, UninstallPath64),
        (RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, UninstallPath64),
        (RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, UninstallPath32),
        (RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, UninstallPath64),
        (RegistryHiveKind.CurrentUser, RegistryViewKind.Registry32, UninstallPath64),
        (RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, UninstallPath32)
    ];

    private readonly IRegistryReader _registry;

    public InstalledProgramReader(IRegistryReader registry)
    {
        _registry = registry;
    }

    public IReadOnlyList<InstalledProgram> ReadInstalledPrograms(CancellationToken cancellationToken = default)
    {
        var deduplicated = new Dictionary<string, InstalledProgram>(StringComparer.OrdinalIgnoreCase);

        foreach (var (hive, view, basePath) in UninstallSources)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var subKeyNames = _registry.GetSubKeyNames(hive, view, basePath);
            foreach (var subKeyName in subKeyNames)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var fullKeyPath = $"{basePath}\\{subKeyName}";
                var program = TryReadProgram(hive, view, fullKeyPath, subKeyName);
                if (program is null)
                {
                    continue;
                }

                var dedupKey = BuildDedupKey(program);
                if (deduplicated.TryGetValue(dedupKey, out var existing))
                {
                    deduplicated[dedupKey] = MergeRicher(existing, program);
                }
                else
                {
                    deduplicated[dedupKey] = program;
                }
            }
        }

        return deduplicated.Values.ToList();
    }

    private InstalledProgram? TryReadProgram(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string subKeyName)
    {
        var displayName = ReadString(hive, view, keyPath, "DisplayName");
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return null;
        }

        if (ReadInt(hive, view, keyPath, "SystemComponent") == 1)
        {
            return null;
        }

        var parentKeyName = ReadString(hive, view, keyPath, "ParentKeyName");
        if (!string.IsNullOrWhiteSpace(parentKeyName))
        {
            return null;
        }

        var releaseType = ReadString(hive, view, keyPath, "ReleaseType");
        if (IsUpdateReleaseType(releaseType))
        {
            return null;
        }

        var publisher = ReadString(hive, view, keyPath, "Publisher");
        var displayVersion = ReadString(hive, view, keyPath, "DisplayVersion");
        var installDateRaw = ReadString(hive, view, keyPath, "InstallDate");
        var installDate = ProgramParsingHelpers.ParseInstallDate(installDateRaw);
        var estimatedSizeKb = ReadPositiveLong(hive, view, keyPath, "EstimatedSize");
        var installLocation = ReadString(hive, view, keyPath, "InstallLocation");
        var displayIcon = ReadString(hive, view, keyPath, "DisplayIcon");
        var uninstallString = ReadString(hive, view, keyPath, "UninstallString");
        var quietUninstallString = ReadString(hive, view, keyPath, "QuietUninstallString");

        return new InstalledProgram(
            DisplayName: displayName,
            Publisher: publisher,
            DisplayVersion: displayVersion,
            InstallDate: installDate,
            EstimatedSizeKb: estimatedSizeKb,
            InstallLocation: installLocation,
            DisplayIcon: displayIcon,
            UninstallString: uninstallString,
            QuietUninstallString: quietUninstallString,
            RegistryKeyName: subKeyName,
            RegistryKeyPath: keyPath,
            RegistryHive: hive,
            RegistryView: view);
    }

    private string ReadString(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName)
    {
        var raw = _registry.GetValue(hive, view, keyPath, valueName);
        return raw?.ToString()?.Trim() ?? string.Empty;
    }

    private int? ReadInt(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName)
    {
        var raw = _registry.GetValue(hive, view, keyPath, valueName);
        if (raw is null)
        {
            return null;
        }

        return raw switch
        {
            int i => i,
            long l => (int)l,
            string s when int.TryParse(s.Trim(), out var parsed) => parsed,
            _ => null
        };
    }

    private long? ReadPositiveLong(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string valueName)
    {
        var raw = _registry.GetValue(hive, view, keyPath, valueName);
        if (raw is null)
        {
            return null;
        }

        long? parsed = raw switch
        {
            int i => i,
            uint u => u,
            long l => l,
            string s when long.TryParse(s.Trim(), out var v) => v,
            _ => null
        };

        return parsed is > 0 ? parsed : null;
    }

    private static bool IsUpdateReleaseType(string releaseType)
    {
        if (string.IsNullOrWhiteSpace(releaseType))
        {
            return false;
        }

        return releaseType.Contains("Update", StringComparison.OrdinalIgnoreCase)
            || releaseType.Contains("Hotfix", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildDedupKey(InstalledProgram p)
    {
        return $"{p.DisplayName.Trim()}|{p.DisplayVersion.Trim()}|{p.Publisher.Trim()}";
    }

    private static InstalledProgram MergeRicher(InstalledProgram a, InstalledProgram b)
    {
        return a with
        {
            InstallDate = a.InstallDate ?? b.InstallDate,
            EstimatedSizeKb = a.EstimatedSizeKb ?? b.EstimatedSizeKb,
            InstallLocation = !string.IsNullOrWhiteSpace(a.InstallLocation) ? a.InstallLocation : b.InstallLocation,
            DisplayIcon = !string.IsNullOrWhiteSpace(a.DisplayIcon) ? a.DisplayIcon : b.DisplayIcon,
            UninstallString = !string.IsNullOrWhiteSpace(a.UninstallString) ? a.UninstallString : b.UninstallString,
            QuietUninstallString = !string.IsNullOrWhiteSpace(a.QuietUninstallString) ? a.QuietUninstallString : b.QuietUninstallString
        };
    }
}
