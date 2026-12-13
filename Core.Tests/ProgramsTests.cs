using Rootout.Core.Programs;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class FakeRegistryReader : IRegistryReader
{
    private readonly Dictionary<(RegistryHiveKind Hive, RegistryViewKind View, string Path), Dictionary<string, object?>> _keys =
        new(new KeyComparer());

    public void SetValue(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath, string valueName, object? value)
    {
        var key = (hive, view, subKeyPath.Trim('\\'));
        if (!_keys.TryGetValue(key, out var values))
        {
            values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            _keys[key] = values;
        }

        values[valueName] = value;
    }

    public IReadOnlyList<string> GetSubKeyNames(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath)
    {
        var normalized = subKeyPath.Trim('\\');
        var prefix = normalized + "\\";
        var subKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (kHive, kView, kPath) in _keys.Keys)
        {
            if (kHive != hive || kView != view)
            {
                continue;
            }

            if (kPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = kPath[prefix.Length..];
                var sep = rest.IndexOf('\\');
                var child = sep >= 0 ? rest[..sep] : rest;
                if (!string.IsNullOrEmpty(child))
                {
                    subKeys.Add(child);
                }
            }
        }

        return subKeys.ToList();
    }

    public IReadOnlyList<string> GetValueNames(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath)
    {
        return _keys.TryGetValue((hive, view, subKeyPath.Trim('\\')), out var values)
            ? values.Keys.ToList()
            : [];
    }

    public object? GetValue(RegistryHiveKind hive, RegistryViewKind view, string subKeyPath, string valueName)
    {
        if (_keys.TryGetValue((hive, view, subKeyPath.Trim('\\')), out var values) &&
            values.TryGetValue(valueName, out var value))
        {
            return value;
        }

        return null;
    }

    private sealed class KeyComparer : IEqualityComparer<(RegistryHiveKind Hive, RegistryViewKind View, string Path)>
    {
        public bool Equals((RegistryHiveKind Hive, RegistryViewKind View, string Path) x, (RegistryHiveKind Hive, RegistryViewKind View, string Path) y)
        {
            return x.Hive == y.Hive
                && x.View == y.View
                && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode((RegistryHiveKind Hive, RegistryViewKind View, string Path) obj)
        {
            return HashCode.Combine(obj.Hive, obj.View, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path));
        }
    }
}

public sealed class ProgramsTests
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    [Fact]
    public void InstalledProgramReader_FiltersInvalidEntriesAndDeduplicates()
    {
        var reg = new FakeRegistryReader();

        // Geçerli program (HKLM 64)
        var app1 = $@"{UninstallPath}\AppOne";
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, app1, "DisplayName", "MyApp");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, app1, "Publisher", "Acme");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, app1, "DisplayVersion", "2.0");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, app1, "InstallDate", "20260115");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, app1, "EstimatedSize", 20480);
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, app1, "UninstallString", @"C:\Program Files\MyApp\uninstall.exe");

        // Aynı programın kopyası (HKCU 64) — InstallLocation bilgisi burada var, birleştirilmeli
        var app1Dup = $@"{UninstallPath}\AppOneUser";
        reg.SetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, app1Dup, "DisplayName", "MyApp");
        reg.SetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, app1Dup, "Publisher", "Acme");
        reg.SetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, app1Dup, "DisplayVersion", "2.0");
        reg.SetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, app1Dup, "InstallLocation", @"C:\Program Files\MyApp");

        // Filtrelenecek: boş DisplayName
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, $@"{UninstallPath}\EmptyName", "Publisher", "Nobody");

        // Filtrelenecek: SystemComponent = 1
        var sysComp = $@"{UninstallPath}\SysComp";
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, sysComp, "DisplayName", "SystemHidden");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, sysComp, "SystemComponent", 1);

        // Filtrelenecek: ParentKeyName dolu
        var parentKey = $@"{UninstallPath}\Patch";
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, parentKey, "DisplayName", "MyApp Patch");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, parentKey, "ParentKeyName", "AppOne");

        // Filtrelenecek: ReleaseType = Update / Hotfix
        var update = $@"{UninstallPath}\Update1";
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, update, "DisplayName", "KB123456");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, update, "ReleaseType", "Security Update");

        var hotfix = $@"{UninstallPath}\Hotfix1";
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, hotfix, "DisplayName", "HF999");
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, hotfix, "ReleaseType", "Hotfix");

        var reader = new InstalledProgramReader(reg);
        var list = reader.ReadInstalledPrograms();

        Assert.Single(list);
        Assert.Equal("MyApp", list[0].DisplayName);
        Assert.Equal("Acme", list[0].Publisher);
        Assert.Equal("2.0", list[0].DisplayVersion);
        Assert.Equal(new DateTime(2026, 1, 15), list[0].InstallDate);
        Assert.Equal(20480, list[0].EstimatedSizeKb);
        Assert.Equal(@"C:\Program Files\MyApp", list[0].InstallLocation);
        Assert.Equal(@"C:\Program Files\MyApp\uninstall.exe", list[0].UninstallString);
    }

    [Fact]
    public void Rot13_FileTime_DevicePath_And_UserAssist_Parsing()
    {
        // ROT13
        var encoded = ProgramParsingHelpers.DecodeRot13(@"C:\Program Files\App\app.exe");
        Assert.Equal(@"C:\Program Files\App\app.exe", ProgramParsingHelpers.DecodeRot13(encoded));

        // FILETIME
        var expectedUtc = new DateTime(2026, 5, 10, 14, 30, 0, DateTimeKind.Utc);
        var ftBytes = BitConverter.GetBytes(expectedUtc.ToFileTimeUtc());
        Assert.True(ProgramParsingHelpers.TryParseFileTimeUtc(ftBytes, 0, out var parsedUtc));
        Assert.Equal(expectedUtc, parsedUtc);

        // Geçersiz (0) FILETIME
        Assert.False(ProgramParsingHelpers.TryParseFileTimeUtc(new byte[8], 0, out _));

        // \Device\HarddiskVolumeN -> C:\
        var converter = new DevicePathConverter(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"\Device\HarddiskVolume3"] = "C:"
        });
        Assert.Equal(@"C:\Games\Demo\demo.exe", converter.ConvertToDrivePath(@"\Device\HarddiskVolume3\Games\Demo\demo.exe"));

        // UserAssist 72-byte offset 60 + KnownFolder GUID
        var progFilesGuid = Guid.Parse("{6D809377-6AF0-444B-8957-A3773F02200E}");
        var resolver = new KnownFolderResolver(g => g == progFilesGuid ? @"C:\Program Files" : null);

        var reg = new FakeRegistryReader();
        var uaCountPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}\Count";
        var uaRecord = new byte[72];
        Array.Copy(ftBytes, 0, uaRecord, 60, 8);

        var rawPath = "{6D809377-6AF0-444B-8957-A3773F02200E}\\DemoApp\\demo.exe";
        var rotName = ProgramParsingHelpers.DecodeRot13(rawPath);
        reg.SetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, uaCountPath, rotName, uaRecord);
        reg.SetValue(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry64, uaCountPath, ProgramParsingHelpers.DecodeRot13("UEME_CTLSESSION"), new byte[1612]);

        // BAM entry
        var sid = "S-1-5-21-TEST";
        var bamPath = $@"SYSTEM\CurrentControlSet\Services\bam\State\UserSettings\{sid}";
        var bamTime = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        var bamBytes = new byte[24];
        Array.Copy(BitConverter.GetBytes(bamTime.ToFileTimeUtc()), 0, bamBytes, 0, 8);
        reg.SetValue(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, bamPath, @"\Device\HarddiskVolume3\Tools\tool.exe", bamBytes);

        var usageReader = new UsageHistoryReader(reg, converter, resolver, sid);
        var entries = usageReader.ReadAll();

        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.Source == UsageHistoryReader.BamSource && e.NormalizedPath == @"C:\Tools\tool.exe" && e.LastUsedUtc == bamTime);
        Assert.Contains(entries, e => e.Source == UsageHistoryReader.UserAssistSource && e.NormalizedPath == @"C:\Program Files\DemoApp\demo.exe" && e.LastUsedUtc == expectedUtc);
    }

    [Fact]
    public void ProgramUsageMatcher_MatchesInstallLocation_DisplayIcon_NoMatch_AndPicksNewest()
    {
        var older = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc);
        var newer = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        var programs = new List<InstalledProgram>
        {
            new("ByLocation", "Pub", "1.0", null, null, @"C:\Apps\Alpha", "", "", ""),
            new("ByIcon", "Pub", "1.0", null, null, "", "\"C:\\Apps\\Beta\\beta.exe\",0", "", ""),
            new("NoMatch", "Pub", "1.0", null, null, @"C:\Apps\Gamma", "", "", "")
        };

        var usage = new List<UsageEntry>
        {
            new(@"C:\Apps\Alpha\old.exe", @"C:\Apps\Alpha\old.exe", older, UsageHistoryReader.UserAssistSource),
            new(@"C:\Apps\Alpha\sub\main.exe", @"C:\Apps\Alpha\sub\main.exe", newer, UsageHistoryReader.BamSource),
            new(@"C:\Apps\Beta\beta.exe", @"C:\Apps\Beta\beta.exe", older, UsageHistoryReader.UserAssistSource)
        };

        var matched = ProgramUsageMatcher.AttachUsage(programs, usage);

        Assert.Equal(newer, matched[0].LastUsed);
        Assert.Equal(UsageHistoryReader.BamSource, matched[0].LastUsedSource);

        Assert.Equal(older, matched[1].LastUsed);
        Assert.Equal(UsageHistoryReader.UserAssistSource, matched[1].LastUsedSource);

        Assert.Null(matched[2].LastUsed);
        Assert.Equal(string.Empty, matched[2].LastUsedSource);
    }

    [Theory]
    [InlineData(null, "Bilinmiyor")]
    [InlineData(0, "Bugün")]
    [InlineData(1, "Dün")]
    [InlineData(2, "2 gün önce")]
    [InlineData(30, "30 gün önce")]
    [InlineData(31, "1 ay önce")]
    [InlineData(364, "12 ay önce")]
    [InlineData(365, "1 yıl önce")]
    public void LastUsedFormatter_HandlesAllBoundaryValues(int? daysAgo, string expected)
    {
        var reference = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        DateTime? lastUsed = daysAgo.HasValue ? reference.AddDays(-daysAgo.Value) : null;

        Assert.Equal(expected, LastUsedFormatter.Format(lastUsed, reference));
    }

    [Fact]
    public void SortingByLastUsed_AlwaysPlacesUnknownAtEnd()
    {
        var tOld = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var tNew = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

        var programs = new List<InstalledProgram>
        {
            new("UnknownA", "", "", null, null, "", "", "", "", LastUsed: null),
            new("NewApp", "", "", null, null, "", "", "", "", LastUsed: tNew),
            new("OldApp", "", "", null, null, "", "", "", "", LastUsed: tOld),
            new("UnknownB", "", "", null, null, "", "", "", "", LastUsed: null)
        };

        var asc = ProgramListService.FilterAndSort(programs, null, ProgramSortColumn.LastUsed, ascending: true);
        Assert.Equal(["OldApp", "NewApp", "UnknownA", "UnknownB"], asc.Select(p => p.DisplayName));

        var desc = ProgramListService.FilterAndSort(programs, null, ProgramSortColumn.LastUsed, ascending: false);
        Assert.Equal(["NewApp", "OldApp", "UnknownA", "UnknownB"], desc.Select(p => p.DisplayName));
    }
}
