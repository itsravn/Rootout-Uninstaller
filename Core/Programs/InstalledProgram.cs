namespace Rootout.Core.Programs;

public sealed record InstalledProgram(
    string DisplayName,
    string Publisher,
    string DisplayVersion,
    DateTime? InstallDate,
    long? EstimatedSizeKb,
    string InstallLocation,
    string DisplayIcon,
    string UninstallString,
    string QuietUninstallString,
    DateTime? LastUsed = null,
    string LastUsedSource = "",
    string RegistryKeyName = "",
    string RegistryKeyPath = "",
    RegistryHiveKind RegistryHive = RegistryHiveKind.LocalMachine,
    RegistryViewKind RegistryView = RegistryViewKind.Registry64)
{
    public long? EstimatedSizeBytes => EstimatedSizeKb.HasValue ? EstimatedSizeKb.Value * 1024L : null;
}

public sealed record UsageEntry(
    string RawPath,
    string NormalizedPath,
    DateTime LastUsedUtc,
    string Source);
