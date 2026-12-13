namespace Rootout.Core.Programs;

public static class ProgramUsageMatcher
{
    public static IReadOnlyList<InstalledProgram> AttachUsage(
        IReadOnlyList<InstalledProgram> programs,
        IReadOnlyList<UsageEntry> usageEntries)
    {
        if (programs.Count == 0 || usageEntries.Count == 0)
        {
            return programs;
        }

        var result = new List<InstalledProgram>(programs.Count);

        foreach (var program in programs)
        {
            var normalizedInstallDir = ProgramParsingHelpers.NormalizeDirectoryPath(program.InstallLocation);
            var installDirPrefix = string.IsNullOrEmpty(normalizedInstallDir)
                ? string.Empty
                : normalizedInstallDir + Path.DirectorySeparatorChar;
            var normalizedDisplayIcon = ProgramParsingHelpers.NormalizeExecutablePath(program.DisplayIcon);

            UsageEntry? latestMatch = null;

            foreach (var entry in usageEntries)
            {
                if (!IsMatch(entry.NormalizedPath, installDirPrefix, normalizedDisplayIcon))
                {
                    continue;
                }

                if (latestMatch is null || entry.LastUsedUtc > latestMatch.LastUsedUtc)
                {
                    latestMatch = entry;
                }
            }

            result.Add(latestMatch is not null
                ? program with { LastUsed = latestMatch.LastUsedUtc, LastUsedSource = latestMatch.Source }
                : program);
        }

        return result;
    }

    private static bool IsMatch(string normalizedEntryPath, string installDirPrefix, string normalizedDisplayIcon)
    {
        if (string.IsNullOrEmpty(normalizedEntryPath))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(installDirPrefix) &&
            normalizedEntryPath.StartsWith(installDirPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(normalizedDisplayIcon) &&
            string.Equals(normalizedEntryPath, normalizedDisplayIcon, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }
}
