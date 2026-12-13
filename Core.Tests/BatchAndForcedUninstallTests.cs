using System.Text;
using System.Text.Json;
using Rootout.Core.Cleanup;
using Rootout.Core.Programs;
using Rootout.Core.Uninstall;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class SilentUninstallResolverTests
{
    private const string Guid = "{11111111-2222-3333-4444-555555555555}";

    private static InstalledProgram Program(string uninstall, string quiet = "") =>
        new("App", "Pub", "1.0", null, null, string.Empty, string.Empty, uninstall, quiet);

    [Fact]
    public void Msi_NotElevated_UsesPassiveWithProductCode()
    {
        var plan = SilentUninstallResolver.Resolve(Program($"MsiExec.exe /I{Guid}"), preferSilent: true, isElevated: false);

        Assert.NotNull(plan);
        Assert.True(plan.IsSilent);
        Assert.True(plan.IsMsi);
        Assert.Equal(InstallerTechnology.Msi, plan.Technology);
        Assert.Equal($"/X{Guid} /passive /norestart", plan.Arguments);
    }

    [Fact]
    public void Msi_Elevated_UsesQn()
    {
        var plan = SilentUninstallResolver.Resolve(Program($"MsiExec.exe /X{Guid} /qb"), preferSilent: true, isElevated: true);
        Assert.Equal($"/X{Guid} /qn /norestart", plan!.Arguments);
    }

    [Fact]
    public void QuietUninstallString_IsPreferredWhenSilent()
    {
        var plan = SilentUninstallResolver.Resolve(
            Program(@"""C:\Apps\Foo\uninstall.exe""", @"""C:\Apps\Foo\uninstall.exe"" --quiet"),
            preferSilent: true,
            sniffer: _ => InstallerTechnology.Unknown);

        Assert.Equal(InstallerTechnology.QuietUninstallString, plan!.Technology);
        Assert.True(plan.IsSilent);
        Assert.Equal("--quiet", plan.Arguments);
    }

    [Fact]
    public void NotSilent_UsesNormalUninstallStringEvenIfQuietExists()
    {
        var plan = SilentUninstallResolver.Resolve(
            Program(@"""C:\Apps\Foo\uninstall.exe"" /x", @"""C:\Apps\Foo\uninstall.exe"" --quiet"),
            preferSilent: false);

        Assert.False(plan!.IsSilent);
        Assert.Equal("/x", plan.Arguments);
    }

    [Fact]
    public void Inno_DetectedByFileName_AddsVerySilent()
    {
        var plan = SilentUninstallResolver.Resolve(
            Program(@"""C:\Program Files\Foo\unins000.exe"" /SILENT"),
            preferSilent: true,
            sniffer: _ => throw new InvalidOperationException("Ada göre bulunmalı, dosya okunmamalı"));

        Assert.Equal(InstallerTechnology.InnoSetup, plan!.Technology);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", plan.Arguments);
    }

    [Fact]
    public void Nsis_DetectedBySniffer_AddsSAndWaitDirectoryLast()
    {
        var dir = Path.Combine(Path.GetTempPath(), "Foo Bar");
        var plan = SilentUninstallResolver.Resolve(
            Program($"\"{Path.Combine(dir, "uninst.exe")}\" /lang=1055"),
            preferSilent: true,
            sniffer: _ => InstallerTechnology.Nsis);

        Assert.Equal(InstallerTechnology.Nsis, plan!.Technology);
        Assert.True(plan.IsSilent);
        Assert.Equal($"/lang=1055 /S _?={dir}", plan.Arguments);
    }

    [Fact]
    public void UnknownExe_FallsBackToNormalUi()
    {
        var plan = SilentUninstallResolver.Resolve(
            Program(@"""C:\Apps\Foo\remove.exe"" -x"),
            preferSilent: true,
            sniffer: _ => InstallerTechnology.Unknown);

        Assert.False(plan!.IsSilent);
        Assert.Equal(InstallerTechnology.Unknown, plan.Technology);
        Assert.Equal("-x", plan.Arguments);
    }

    [Fact]
    public void EmptyUninstallString_ReturnsNull()
    {
        Assert.Null(SilentUninstallResolver.Resolve(Program(string.Empty), preferSilent: true));
    }

    [Fact]
    public void SniffBytes_RecognizesNsisAndInno()
    {
        Assert.Equal(InstallerTechnology.Nsis, SilentUninstallResolver.SniffBytesForTechnology("MZ....Nullsoft.NSIS.exehead"u8));
        Assert.Equal(InstallerTechnology.InnoSetup, SilentUninstallResolver.SniffBytesForTechnology("MZ...Inno Setup Uninstall"u8));
        Assert.Equal(InstallerTechnology.Unknown, SilentUninstallResolver.SniffBytesForTechnology("MZ...nothing"u8));
    }

    [Fact]
    public void UninstallerFileMissing_OnlyForFullyQualifiedPaths()
    {
        Assert.False(UninstallerRunner.IsUninstallerFileMissing("msiexec.exe"));
        Assert.True(UninstallerRunner.IsUninstallerFileMissing(Path.Combine(Path.GetTempPath(), $"nope_{System.Guid.NewGuid():N}.exe")));
        Assert.True(UninstallerRunner.IsUninstallerFileMissing(string.Empty));
    }
}

public sealed class BatchUninstallServiceTests
{
    private sealed class FakeExecutor : IUninstallExecutor
    {
        public List<string> Calls { get; } = [];
        public Dictionary<string, UninstallRunStatus> Outcomes { get; } = [];
        public Action<string>? OnRun { get; set; }

        public Task<UninstallRunResult> RunUninstallAsync(InstalledProgram program, bool preferSilent, CancellationToken cancellationToken)
        {
            Calls.Add($"{program.DisplayName}:{preferSilent}");
            OnRun?.Invoke(program.DisplayName);
            if (program.DisplayName == "Boom")
            {
                throw new InvalidOperationException();
            }

            var status = Outcomes.GetValueOrDefault(program.DisplayName, UninstallRunStatus.Completed);
            return Task.FromResult(new UninstallRunResult(status, 0, WasSilent: preferSilent));
        }
    }

    private sealed class ListProgress<T> : IProgress<T>
    {
        public List<T> Items { get; } = [];
        public void Report(T value) => Items.Add(value);
    }

    private static InstalledProgram P(string name, string installDir = "") =>
        new(name, "Pub", "1.0", null, null, installDir, string.Empty, "x.exe", string.Empty);

    [Fact]
    public async Task RunAsync_RunsSequentially_AndCountsOutcomes()
    {
        var executor = new FakeExecutor();
        executor.Outcomes["B"] = UninstallRunStatus.StillInstalled;
        executor.Outcomes["C"] = UninstallRunStatus.UninstallerMissing;
        executor.Outcomes["D"] = UninstallRunStatus.Cancelled;
        var progress = new ListProgress<BatchUninstallProgress>();

        var result = await new BatchUninstallService(executor).RunAsync([P("A"), P("B"), P("C"), P("D"), P("Boom")], preferSilent: true, progress);

        Assert.Equal(["A:True", "B:True", "C:True", "D:True", "Boom:True"], executor.Calls);
        Assert.Equal(1, result.CompletedCount);
        Assert.Equal(1, result.SilentCount);
        Assert.Equal(1, result.StillInstalledCount);
        Assert.Equal(1, result.MissingCount);
        Assert.Equal(1, result.CancelledCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(["A"], result.Removed.Select(p => p.DisplayName));
        Assert.Equal(["C"], result.Missing.Select(p => p.DisplayName));
        Assert.False(result.WasCancelled);

        // İlerleme hiç geri gitmez ve 1'de biter.
        var fractions = progress.Items.Select(p => p.Fraction).ToList();
        Assert.Equal(fractions.OrderBy(f => f), fractions);
        Assert.Equal(1, fractions[^1]);
        Assert.Contains(progress.Items, p => p.ProgramName == "C" && p.Index == 3 && p.Count == 5);
    }

    [Fact]
    public async Task RunAsync_Cancel_StopsBeforeNextProgram()
    {
        using var cts = new CancellationTokenSource();
        var executor = new FakeExecutor { OnRun = name => { if (name == "B") cts.Cancel(); } };

        var result = await new BatchUninstallService(executor).RunAsync([P("A"), P("B"), P("C")], preferSilent: false, null, cts.Token);

        Assert.Equal(["A:False", "B:False"], executor.Calls);
        Assert.True(result.WasCancelled);
        Assert.Equal(2, result.Items.Count);
    }

    [Fact]
    public void ScanCombined_DeduplicatesAndKeepsCautiousRisk_AndPassesOnlyStillInstalled()
    {
        var removed = new[] { P("A"), P("B") };
        var stillInstalled = new[] { P("Keep") };
        var seenOthers = new List<string>();

        var merged = BatchUninstallService.ScanCombined(removed, stillInstalled, (program, others, _) =>
        {
            seenOthers.AddRange(others.Select(o => o.DisplayName));
            return program.DisplayName == "A"
                ? [new LeftoverCandidate(LeftoverKind.Folder, @"C:\Shared", 10, LeftoverRisk.Safe, Owner: "A"),
                   new LeftoverCandidate(LeftoverKind.Folder, @"C:\OnlyA", 5, LeftoverRisk.Safe, Owner: "A")]
                : [new LeftoverCandidate(LeftoverKind.Folder, @"c:\shared", 10, LeftoverRisk.Uncertain, Owner: "B")];
        });

        Assert.Equal(2, merged.Count);
        Assert.Equal(LeftoverRisk.Uncertain, merged.Single(c => c.FullPath.Equals(@"C:\Shared", StringComparison.OrdinalIgnoreCase)).Risk);
        Assert.All(seenOthers, n => Assert.Equal("Keep", n));
    }
}

public sealed class ForcedUninstallTests : IDisposable
{
    private readonly string _sandbox;
    private readonly string _appRoot;
    private readonly string _installDir;
    private readonly string _startMenu;
    private readonly string _desktop;
    private readonly string _backupRoot;

    public ForcedUninstallTests()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Forced_{System.Guid.NewGuid():N}");
        _appRoot = Path.Combine(_sandbox, "Apps");
        _installDir = Path.Combine(_appRoot, "OrbitEditor");
        _startMenu = Path.Combine(_sandbox, "StartMenu", "Programs");
        _desktop = Path.Combine(_sandbox, "Desktop");
        _backupRoot = Path.Combine(_sandbox, "Rootout", "backup");
        Directory.CreateDirectory(_installDir);
        Directory.CreateDirectory(_startMenu);
        Directory.CreateDirectory(_desktop);
        File.WriteAllText(Path.Combine(_installDir, "orbit.exe"), "exe");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_sandbox, recursive: true);
        }
        catch
        {
        }
    }

    private LeftoverSafetyGuard CreateGuard()
        => new LeftoverSafetyGuard([_appRoot]).WithShortcutRoots([_startMenu, _desktop]);

    private InstalledProgram Orbit(string uninstall = "") => new(
        "Orbit Editor", "Orbit Labs", "2.0", null, null, _installDir, Path.Combine(_installDir, "orbit.exe"), uninstall, string.Empty,
        RegistryKeyName: "OrbitEditor",
        RegistryKeyPath: @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OrbitEditor",
        RegistryHive: RegistryHiveKind.LocalMachine,
        RegistryView: RegistryViewKind.Registry32);

    private static IReadOnlyList<LeftoverCandidate> ScanWithInstallFolder(string dir, LeftoverRisk risk) =>
        [new LeftoverCandidate(LeftoverKind.Folder, dir, 3, risk, "Programın ana dosyası hâlâ duruyor", Location: LeftoverLocation.InstallFolder)];

    [Theory]
    [InlineData(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\X", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\X")]
    [InlineData(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\X", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\X")]
    [InlineData(RegistryHiveKind.LocalMachine, RegistryViewKind.Registry64, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\X", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\X")]
    [InlineData(RegistryHiveKind.CurrentUser, RegistryViewKind.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\X", @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\X")]
    public void UninstallEntryPath_MapsHiveAndView(RegistryHiveKind hive, RegistryViewKind view, string keyPath, string expected)
    {
        var program = new InstalledProgram("X", "", "", null, null, "", "", "", "", RegistryKeyPath: keyPath, RegistryHive: hive, RegistryView: view);
        Assert.Equal(expected, ForcedUninstallService.GetUninstallEntryFullPath(program));
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{ABC}", true)]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Foo App", true)]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Foo", true)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", false)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Foo\Sub", false)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\Foo", false)]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\Foo", false)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\..", false)]
    public void IsUninstallEntryKey_OnlyAcceptsSingleUninstallSubkey(string path, bool expected)
    {
        Assert.Equal(expected, LeftoverSafetyGuard.IsUninstallEntryKey(path));
    }

    [Fact]
    public void Guard_HklmUninstallEntry_OnlyAllowedAfterExplicitAllowance()
    {
        var guard = CreateGuard();
        const string entry = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OrbitEditor";

        Assert.False(guard.IsAllowedRegistryKey(entry));
        Assert.True(guard.AllowUninstallEntry(entry));
        Assert.True(guard.IsAllowedRegistryKey(entry));
        Assert.False(guard.IsAllowedRegistryKey(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Other"));
        Assert.False(guard.AllowUninstallEntry(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\Evil"));
    }

    [Fact]
    public void Guard_Shortcuts_OnlyLnkInsideShortcutRoots()
    {
        var guard = CreateGuard();
        var lnk = Path.Combine(_startMenu, "Orbit", "Orbit Editor.lnk");
        Directory.CreateDirectory(Path.GetDirectoryName(lnk)!);
        File.WriteAllText(lnk, "x");
        var txt = Path.Combine(_startMenu, "readme.txt");
        File.WriteAllText(txt, "x");
        var outside = Path.Combine(_sandbox, "Orbit.lnk");
        File.WriteAllText(outside, "x");

        Assert.True(guard.IsShortcutPath(lnk));
        Assert.False(guard.IsShortcutPath(txt));
        Assert.False(guard.IsShortcutPath(outside));
        Assert.False(guard.IsShortcutPath(_startMenu + Path.DirectorySeparatorChar + ".lnk" + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "x.lnk"));

        Assert.False(guard.IsAllowedFileSystemPath(lnk));
        Assert.True(guard.AllowShortcut(lnk));
        Assert.True(guard.IsAllowedFileSystemPath(lnk));
        Assert.False(guard.AllowShortcut(outside));
    }

    [Fact]
    public void BuildPlan_IncludesEntryInstallFolderAndShortcuts()
    {
        var guard = CreateGuard();
        guard.AllowExactPath(_installDir);

        var goodLnk = Path.Combine(_startMenu, "Orbit Editor.lnk");
        var uninstallLnk = Path.Combine(_startMenu, "Uninstall Orbit.lnk");
        var foreignLnk = Path.Combine(_desktop, "Other.lnk");
        var advertisedLnk = Path.Combine(_desktop, "Orbit Editor (x64).lnk");
        foreach (var f in new[] { goodLnk, uninstallLnk, foreignLnk, advertisedLnk })
        {
            File.WriteAllText(f, "x");
        }

        var targets = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [goodLnk] = Path.Combine(_installDir, "orbit.exe"),
            [uninstallLnk] = Path.Combine(_installDir, "uninst.exe"),
            [foreignLnk] = Path.Combine(_sandbox, "Other", "other.exe"),
            [advertisedLnk] = null
        };

        var service = new ForcedUninstallService(guard, (_, _, _) => ScanWithInstallFolder(_installDir, LeftoverRisk.Uncertain), NullCleanupLogger.Instance, p => targets.GetValueOrDefault(p));
        var plan = service.BuildPlan(Orbit(), []);

        var entry = plan.Candidates[0];
        Assert.Equal(LeftoverLocation.UninstallEntry, entry.Location);
        Assert.Equal(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\OrbitEditor", entry.FullPath);
        Assert.Equal(LeftoverRisk.Safe, entry.Risk);

        var install = plan.Candidates.Single(c => c.Location == LeftoverLocation.InstallFolder);
        Assert.Equal(LeftoverRisk.Safe, install.Risk);

        var shortcuts = plan.Candidates.Where(c => c.Location == LeftoverLocation.Shortcut).ToList();
        Assert.Contains(shortcuts, c => c.FullPath == goodLnk && c.Risk == LeftoverRisk.Safe);
        Assert.Contains(shortcuts, c => c.FullPath == uninstallLnk && c.Risk == LeftoverRisk.Safe);
        Assert.Contains(shortcuts, c => c.FullPath == advertisedLnk && c.Risk == LeftoverRisk.Uncertain);
        Assert.DoesNotContain(shortcuts, c => c.FullPath == foreignLnk);

        Assert.True(guard.IsAllowedFileSystemPath(goodLnk));
        Assert.False(guard.IsAllowedFileSystemPath(foreignLnk));
    }

    [Fact]
    public void BuildPlan_InstallFolderSharedWithOtherProgram_StaysUncertain()
    {
        var guard = CreateGuard();
        var service = new ForcedUninstallService(guard, (_, _, _) => ScanWithInstallFolder(_installDir, LeftoverRisk.Uncertain), NullCleanupLogger.Instance, _ => null);
        var other = new InstalledProgram("Orbit Plugin", "", "", null, null, Path.Combine(_installDir, "plugins"), "", "", "");

        var plan = service.BuildPlan(Orbit(), [other]);

        Assert.Equal(LeftoverRisk.Uncertain, plan.Candidates.Single(c => c.Location == LeftoverLocation.InstallFolder).Risk);
    }

    [Fact]
    public void IsUninstallerMissing_DetectsEmptyAndMissingFile()
    {
        Assert.True(ForcedUninstallService.IsUninstallerMissing(Orbit()));
        Assert.True(ForcedUninstallService.IsUninstallerMissing(Orbit($"\"{Path.Combine(_installDir, "gone.exe")}\"")));
        Assert.False(ForcedUninstallService.IsUninstallerMissing(Orbit($"\"{Path.Combine(_installDir, "orbit.exe")}\" /uninstall")));
        Assert.False(ForcedUninstallService.IsUninstallerMissing(Orbit("MsiExec.exe /X{11111111-2222-3333-4444-555555555555}")));
    }

    [Fact]
    public void BackupAndDelete_ForcedItems_AreBackedUpDeletedAndRestorable()
    {
        var guard = CreateGuard();
        guard.AllowExactPath(_installDir);
        const string entry = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\OrbitEditor";
        guard.AllowUninstallEntry(entry);
        var lnk = Path.Combine(_startMenu, "Orbit", "Orbit Editor.lnk");
        Directory.CreateDirectory(Path.GetDirectoryName(lnk)!);
        File.WriteAllText(lnk, "shortcut");
        guard.AllowShortcut(lnk);

        var reg = new FakeRegistryBackupOperations();
        reg.ExistingKeys.Add(entry);
        var backups = new BackupService(_backupRoot, guard, reg, NullCleanupLogger.Instance);

        var result = backups.BackupAndDelete("Orbit Editor",
        [
            new LeftoverCandidate(LeftoverKind.RegistryKey, entry, 0, LeftoverRisk.Safe, Location: LeftoverLocation.UninstallEntry),
            new LeftoverCandidate(LeftoverKind.File, lnk, 8, LeftoverRisk.Safe, Location: LeftoverLocation.Shortcut),
            new LeftoverCandidate(LeftoverKind.Folder, _installDir, 3, LeftoverRisk.Safe, Location: LeftoverLocation.InstallFolder)
        ], default, null, BackupMode.Always);

        Assert.Equal(3, result.DeletedCount);
        Assert.Empty(result.Skipped);
        Assert.DoesNotContain(entry, reg.ExistingKeys);
        Assert.False(File.Exists(lnk));
        Assert.False(Directory.Exists(_installDir));

        // Boş kalan Başlat menüsü klasörü kaldırılır, kökün kendisi kalır.
        var service = new ForcedUninstallService(guard, (_, _, _) => [], NullCleanupLogger.Instance, _ => null);
        Assert.Equal(1, service.RemoveEmptyShortcutFolders([lnk]));
        Assert.False(Directory.Exists(Path.GetDirectoryName(lnk)));
        Assert.True(Directory.Exists(_startMenu));

        // Geri alma sayfası (yeni oturum: tek tek izinler yok) da geri yükleyebilmeli.
        var freshGuard = new LeftoverSafetyGuard([_appRoot]).WithShortcutRoots([_startMenu, _desktop]);
        // Tek tek izin (AllowExactPath) YOK: kurulum klasörü yine de geri yüklenebilmeli.
        var restore = new BackupService(_backupRoot, freshGuard, reg, NullCleanupLogger.Instance).Restore(result.BackupFolderPath);
        Assert.Equal(3, restore.RestoredCount);
        Assert.Contains(entry, reg.ExistingKeys);
        Assert.True(File.Exists(lnk));
        Assert.True(File.Exists(Path.Combine(_installDir, "orbit.exe")));
    }

    [Fact]
    public void BackupAndDelete_ReportsSkippedItems()
    {
        var guard = CreateGuard();
        var notAllowed = Path.Combine(_sandbox, "Elsewhere", "OrbitData");
        Directory.CreateDirectory(notAllowed);
        var backups = new BackupService(_backupRoot, guard, new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);

        var result = backups.BackupAndDelete("Orbit", [
            new LeftoverCandidate(LeftoverKind.Folder, notAllowed, 0, LeftoverRisk.Safe, Location: LeftoverLocation.ProgramData),
            new LeftoverCandidate(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Orbit", 0, LeftoverRisk.Safe, Location: LeftoverLocation.UninstallEntry)
        ], default, null, BackupMode.Off);

        Assert.Equal(2, result.SkippedCount);
        Assert.Equal(2, result.Skipped.Count);
        Assert.True(Directory.Exists(notAllowed));
    }

    [Fact]
    public void RegFileOnlyTouchesKey_SupportsHklm()
    {
        var file = Path.Combine(_sandbox, "entry.reg");
        File.WriteAllText(file, "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\Orbit]\r\n\"DisplayName\"=\"Orbit\"\r\n", Encoding.Unicode);
        Assert.True(BackupService.RegFileOnlyTouchesKey(file, @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Orbit"));
        Assert.False(BackupService.RegFileOnlyTouchesKey(file, @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Other"));
        Assert.False(BackupService.RegFileOnlyTouchesKey(file, @"HKU\x"));
    }
}

public sealed class ShellLinkReaderTests
{
    private static byte[] Header(uint flags)
    {
        var header = new byte[0x4C];
        BitConverter.GetBytes(0x4Cu).CopyTo(header, 0);
        new Guid("00021401-0000-0000-C000-000000000046").ToByteArray().CopyTo(header, 4);
        BitConverter.GetBytes(flags).CopyTo(header, 0x14);
        return header;
    }

    [Fact]
    public void Parses_UnicodeLocalBasePath_AfterIdList()
    {
        const string target = @"C:\Program Files\Örbit\orbit.exe";
        var unicodePath = Encoding.Unicode.GetBytes(target + "\0");
        var suffix = new byte[] { 0, 0 };

        // LinkInfo (başlık 0x24): yerel yol Unicode ofsetinde.
        const int headerSize = 0x24;
        var size = headerSize + 1 + 1 + unicodePath.Length + suffix.Length;
        var info = new byte[size];
        BitConverter.GetBytes((uint)size).CopyTo(info, 0);
        BitConverter.GetBytes((uint)headerSize).CopyTo(info, 4);
        BitConverter.GetBytes(1u).CopyTo(info, 8);                       // VolumeIDAndLocalBasePath
        BitConverter.GetBytes((uint)headerSize).CopyTo(info, 0x10);      // ANSI yol (boş)
        BitConverter.GetBytes((uint)headerSize + 1).CopyTo(info, 0x18);  // ANSI sonek (boş)
        BitConverter.GetBytes((uint)headerSize + 2).CopyTo(info, 0x1C);  // Unicode yol
        BitConverter.GetBytes((uint)(headerSize + 2 + unicodePath.Length)).CopyTo(info, 0x20);
        unicodePath.CopyTo(info, headerSize + 2);

        var idList = new byte[] { 4, 0, 0xAA, 0xBB, 0xCC, 0xDD };
        var data = Header(0x01 | 0x02 | 0x80).Concat(idList).Concat(info).ToArray();

        Assert.Equal(target, ShellLinkReader.TryParseTargetPath(data));
    }

    [Fact]
    public void Parses_RelativePath_WhenNoLinkInfo()
    {
        var rel = @"..\Apps\orbit.exe";
        var name = "Orbit";
        var data = Header(0x04 | 0x08 | 0x80)
            .Concat(BitConverter.GetBytes((ushort)name.Length)).Concat(Encoding.Unicode.GetBytes(name))
            .Concat(BitConverter.GetBytes((ushort)rel.Length)).Concat(Encoding.Unicode.GetBytes(rel))
            .ToArray();

        Assert.Equal(rel, ShellLinkReader.TryParseTargetPath(data));
    }

    [Fact]
    public void Rejects_GarbageAndAdvertisedShortcuts()
    {
        Assert.Null(ShellLinkReader.TryParseTargetPath(new byte[10]));
        Assert.Null(ShellLinkReader.TryParseTargetPath(Encoding.ASCII.GetBytes(new string('x', 200))));
        Assert.Null(ShellLinkReader.TryParseTargetPath(Header(0x80)));
    }
}

public sealed class ElevationServiceTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Elev_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_sandbox, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void NeedsElevation_ForMachineWideLocationsAndHklm()
    {
        var roots = new[] { Path.Combine(_sandbox, "PF") };
        Assert.True(ElevationService.NeedsElevation(new LeftoverCandidate(LeftoverKind.RegistryKey, @"HKLM\SOFTWARE\X", 0, LeftoverRisk.Safe), roots));
        Assert.False(ElevationService.NeedsElevation(new LeftoverCandidate(LeftoverKind.RegistryKey, @"HKCU\Software\X", 0, LeftoverRisk.Safe), roots));
        Assert.True(ElevationService.NeedsElevation(new LeftoverCandidate(LeftoverKind.Folder, Path.Combine(_sandbox, "PF", "X"), 0, LeftoverRisk.Safe), roots));
        Assert.True(ElevationService.NeedsElevation(new LeftoverCandidate(LeftoverKind.Folder, Path.Combine(_sandbox, "Y"), 0, LeftoverRisk.Safe, Location: LeftoverLocation.ProgramData), roots));
        Assert.False(ElevationService.NeedsElevation(new LeftoverCandidate(LeftoverKind.Folder, Path.Combine(_sandbox, "AppData", "X"), 0, LeftoverRisk.Safe), roots));
    }

    [Fact]
    public void SelectRetryCandidates_KeepsOnlyExistingElevationItems()
    {
        var skipped = new[]
        {
            new LeftoverCandidate(LeftoverKind.Folder, Path.Combine(_sandbox, "A"), 0, LeftoverRisk.Safe, Location: LeftoverLocation.ProgramFiles),
            new LeftoverCandidate(LeftoverKind.Folder, Path.Combine(_sandbox, "B"), 0, LeftoverRisk.Safe, Location: LeftoverLocation.ProgramFiles),
            new LeftoverCandidate(LeftoverKind.Folder, Path.Combine(_sandbox, "C"), 0, LeftoverRisk.Safe, Location: LeftoverLocation.UserAppData)
        };

        var result = ElevationService.SelectRetryCandidates(skipped, c => !c.FullPath.EndsWith("B"));

        Assert.Single(result);
        Assert.EndsWith("A", result[0].FullPath);
    }
}
