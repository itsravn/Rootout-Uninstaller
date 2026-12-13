using System.Security.Principal;

namespace Rootout.Core.Programs;

public sealed class UsageHistoryReader
{
    public const string BamSource = "BAM";
    public const string UserAssistSource = "UserAssist";

    private const string UserAssistBasePath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";
    private const int UserAssistRecordLength = 72;
    private const int UserAssistFileTimeOffset = 60;

    private readonly IRegistryReader _registry;
    private readonly DevicePathConverter _devicePathConverter;
    private readonly KnownFolderResolver _knownFolderResolver;
    private readonly string _userSid;

    public UsageHistoryReader(
        IRegistryReader registry,
        DevicePathConverter? devicePathConverter = null,
        KnownFolderResolver? knownFolderResolver = null,
        string? userSid = null)
    {
        _registry = registry;
        _devicePathConverter = devicePathConverter ?? new DevicePathConverter();
        _knownFolderResolver = knownFolderResolver ?? new KnownFolderResolver();
        _userSid = string.IsNullOrWhiteSpace(userSid) ? GetCurrentUserSid() : userSid;
    }

    public IReadOnlyList<UsageEntry> ReadAll(CancellationToken cancellationToken = default)
    {
        var entries = new List<UsageEntry>();
        entries.AddRange(ReadBamEntries(cancellationToken));
        entries.AddRange(ReadUserAssistEntries(cancellationToken));
        return entries;
    }

    public IReadOnlyList<UsageEntry> ReadBamEntries(CancellationToken cancellationToken = default)
    {
        var results = new List<UsageEntry>();
        if (string.IsNullOrWhiteSpace(_userSid))
        {
            return results;
        }

        string[] bamPaths =
        [
            $@"SYSTEM\CurrentControlSet\Services\bam\State\UserSettings\{_userSid}",
            $@"SYSTEM\CurrentControlSet\Services\bam\UserSettings\{_userSid}"
        ];

        foreach (var bamPath in bamPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var valueNames = _registry.GetValueNames(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, bamPath);
            foreach (var valueName in valueNames)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(valueName) ||
                    string.Equals(valueName, "Version", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(valueName, "SequenceNumber", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var raw = _registry.GetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, bamPath, valueName);
                if (raw is not byte[] bytes || !ProgramParsingHelpers.TryParseFileTimeUtc(bytes, 0, out var lastUsedUtc))
                {
                    continue;
                }

                var drivePath = _devicePathConverter.ConvertToDrivePath(valueName);
                var normalized = ProgramParsingHelpers.NormalizeExecutablePath(drivePath);
                if (string.IsNullOrWhiteSpace(normalized))
                {
                    continue;
                }

                results.Add(new UsageEntry(valueName, normalized, lastUsedUtc, BamSource));
            }
        }

        return results;
    }

    public IReadOnlyList<UsageEntry> ReadUserAssistEntries(CancellationToken cancellationToken = default)
    {
        var results = new List<UsageEntry>();
        var guidSubKeys = _registry.GetSubKeyNames(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, UserAssistBasePath);

        foreach (var guidSubKey in guidSubKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var countPath = $@"{UserAssistBasePath}\{guidSubKey}\Count";
            var valueNames = _registry.GetValueNames(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, countPath);

            foreach (var encodedName in valueNames)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(encodedName))
                {
                    continue;
                }

                var decodedName = ProgramParsingHelpers.DecodeRot13(encodedName);
                if (decodedName.StartsWith("UEME_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var raw = _registry.GetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, countPath, encodedName);
                if (raw is not byte[] bytes || bytes.Length != UserAssistRecordLength)
                {
                    continue;
                }

                if (!ProgramParsingHelpers.TryParseFileTimeUtc(bytes, UserAssistFileTimeOffset, out var lastUsedUtc))
                {
                    continue;
                }

                var resolvedPath = _knownFolderResolver.ResolvePath(decodedName);
                var normalized = ProgramParsingHelpers.NormalizeExecutablePath(resolvedPath);
                if (string.IsNullOrWhiteSpace(normalized))
                {
                    continue;
                }

                results.Add(new UsageEntry(decodedName, normalized, lastUsedUtc, UserAssistSource));
            }
        }

        return results;
    }

    private static string GetCurrentUserSid()
    {
        try
        {
            return WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
