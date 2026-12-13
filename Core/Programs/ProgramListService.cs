namespace Rootout.Core.Programs;

public enum ProgramSortColumn
{
    Name,
    Size,
    InstallDate,
    LastUsed
}

public sealed class ProgramListService
{
    private readonly InstalledProgramReader _programReader;
    private readonly UsageHistoryReader _usageReader;

    public ProgramListService(
        IRegistryReader? registryReader = null,
        DevicePathConverter? devicePathConverter = null,
        KnownFolderResolver? knownFolderResolver = null,
        string? userSid = null)
    {
        var reader = registryReader ?? new WindowsRegistryReader();
        _programReader = new InstalledProgramReader(reader);
        _usageReader = new UsageHistoryReader(reader, devicePathConverter, knownFolderResolver, userSid);
    }

    public IReadOnlyList<InstalledProgram> LoadPrograms(CancellationToken cancellationToken = default)
    {
        var programs = _programReader.ReadInstalledPrograms(cancellationToken);
        var usageEntries = _usageReader.ReadAll(cancellationToken);
        return ProgramUsageMatcher.AttachUsage(programs, usageEntries);
    }

    public static IReadOnlyList<InstalledProgram> FilterAndSort(
        IEnumerable<InstalledProgram> programs,
        string? searchQuery,
        ProgramSortColumn sortColumn,
        bool ascending)
    {
        var filtered = programs;
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var q = searchQuery.Trim();
            filtered = filtered.Where(p =>
                p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Publisher.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.ToList();
        list.Sort((a, b) => ComparePrograms(a, b, sortColumn, ascending));
        return list;
    }

    private static int ComparePrograms(InstalledProgram a, InstalledProgram b, ProgramSortColumn column, bool ascending)
    {
        return column switch
        {
            ProgramSortColumn.Name => CompareName(a, b, ascending),
            ProgramSortColumn.Size => CompareNullable(a.EstimatedSizeKb, b.EstimatedSizeKb, ascending, () => CompareName(a, b, true)),
            ProgramSortColumn.InstallDate => CompareNullable(a.InstallDate, b.InstallDate, ascending, () => CompareName(a, b, true)),
            ProgramSortColumn.LastUsed => CompareNullable(a.LastUsed, b.LastUsed, ascending, () => CompareName(a, b, true)),
            _ => CompareName(a, b, ascending)
        };
    }

    private static int CompareName(InstalledProgram a, InstalledProgram b, bool ascending)
    {
        var cmp = StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        return ascending ? cmp : -cmp;
    }

    private static int CompareNullable<T>(T? a, T? b, bool ascending, Func<int> tieBreaker) where T : struct, IComparable<T>
    {
        // Bilinmiyor / boş değerler her zaman en sona gider.
        if (!a.HasValue && !b.HasValue)
        {
            return tieBreaker();
        }

        if (!a.HasValue)
        {
            return 1;
        }

        if (!b.HasValue)
        {
            return -1;
        }

        var cmp = a.Value.CompareTo(b.Value);
        if (cmp == 0)
        {
            return tieBreaker();
        }

        return ascending ? cmp : -cmp;
    }
}
