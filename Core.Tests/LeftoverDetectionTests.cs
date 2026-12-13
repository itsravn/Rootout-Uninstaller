using Rootout.Core.Cleanup;
using Rootout.Core.Programs;
using Rootout.Core.Uninstall;
using Xunit;

namespace Rootout.Core.Tests;

/// <summary>
/// Genişletilmiş kalıntı taraması (kurulum klasörü, oyun kütüphaneleri, Belgeler) ve
/// "Belgeler ve oyun klasörleri" sahipsiz klasör taraması testleri. Tümü geçici sanal klasörlerde çalışır.
/// </summary>
public sealed class LeftoverDetectionTests : IDisposable
{
    private readonly string _sandbox;
    private readonly string _appData;
    private readonly string _backupRoot;
    private readonly string _steamDir;
    private readonly string _steamLib2;
    private readonly string _noEpic;

    public LeftoverDetectionTests()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Detect_{Guid.NewGuid():N}");
        _appData = Path.Combine(_sandbox, "AppDataRoaming");
        _backupRoot = Path.Combine(_sandbox, "Backups");
        _steamDir = Path.Combine(_sandbox, "Steam");
        _steamLib2 = Path.Combine(_sandbox, "SteamLibrary");
        _noEpic = Path.Combine(_sandbox, "NoEpicHere");

        Directory.CreateDirectory(_appData);
        Directory.CreateDirectory(_backupRoot);
        Directory.CreateDirectory(Path.Combine(_steamDir, "steamapps", "common"));
        Directory.CreateDirectory(Path.Combine(_steamLib2, "steamapps", "common"));

        var escaped = _steamLib2.Replace(@"\", @"\\");
        File.WriteAllText(Path.Combine(_steamDir, "steamapps", "libraryfolders.vdf"), $$"""
            "libraryfolders"
            {
                "0"
                {
                    "path"		"{{_steamDir.Replace(@"\", @"\\")}}"
                    "label"		""
                }
                "1"
                {
                    "path"		"{{escaped}}"
                    "apps"
                    {
                        "4242"		"123456"
                    }
                }
            }
            """);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandbox))
            {
                Directory.Delete(_sandbox, recursive: true);
            }
        }
        catch
        {
        }
    }

    private GameLibraryLocator CreateLocator(string? epicDir = null)
        => new(new FakeRegistryReader(), _steamDir, epicDir ?? _noEpic, NullCleanupLogger.Instance);

    private LeftoverSafetyGuard CreateGuard(GameLibraryLocator locator, params LeftoverRoot[] extra)
    {
        var roots = new List<LeftoverRoot> { new(_appData, LeftoverLocation.UserAppData) };
        roots.AddRange(extra);
        roots.AddRange(locator.GetLibraryRoots());
        return new LeftoverSafetyGuard(roots);
    }

    private static InstalledProgram Program(
        string name,
        string installLocation = "",
        string registryKeyName = "",
        string uninstallString = "",
        string displayIcon = "",
        string publisher = "")
        => new(name, publisher, "1.0", null, null, installLocation, displayIcon, uninstallString, string.Empty,
            RegistryKeyName: registryKeyName);

    private static void WriteFile(string path, string content = "data")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void WriteManifest(string steamApps, string appId, string name, string installDir)
    {
        File.WriteAllText(Path.Combine(steamApps, $"appmanifest_{appId}.acf"), $$"""
            "AppState"
            {
                "appid"		"{{appId}}"
                "name"		"{{name}}"
                "installdir"		"{{installDir}}"
            }
            """);
    }

    // ---------------- Ayrıştırma ----------------

    [Fact]
    public void Vdf_And_Acf_Parsing_And_SteamAppId()
    {
        var libs = GameLibraryLocator.ParseLibraryFoldersVdf("\"path\"\t\t\"D:\\\\SteamLibrary\"\n\"path\" \"E:\\\\Games\\\\Steam\"");
        Assert.Equal([@"D:\SteamLibrary", @"E:\Games\Steam"], libs);

        var acf = GameLibraryLocator.ParseAcfTopLevel("\"AppState\"\n{\n\t\"appid\"\t\t\"730\"\n\t\"name\"\t\t\"Counter-Strike 2\"\n\t\"installdir\"\t\t\"Counter-Strike Global Offensive\"\n}");
        Assert.Equal("730", acf["appid"]);
        Assert.Equal("Counter-Strike 2", acf["name"]);
        Assert.Equal("Counter-Strike Global Offensive", acf["installdir"]);

        Assert.Equal("730", GameLibraryLocator.TryGetSteamAppId(Program("CS2", registryKeyName: "Steam App 730")));
        Assert.Equal("570", GameLibraryLocator.TryGetSteamAppId(Program("Dota 2", uninstallString: "\"C:\\Steam\\steam.exe\" steam://uninstall/570")));
        Assert.Null(GameLibraryLocator.TryGetSteamAppId(Program("Notepad++", registryKeyName: "Notepad++")));
    }

    [Fact]
    public void Locator_FindsAllSteamLibraries_FromLibraryFoldersVdf()
    {
        var locator = CreateLocator();
        var folders = locator.GetSteamAppsFolders();

        Assert.Contains(Path.Combine(_steamDir, "steamapps"), folders, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Path.Combine(_steamLib2, "steamapps"), folders, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, folders.Count);

        var roots = locator.GetLibraryRoots();
        Assert.All(roots, r => Assert.Equal(LeftoverLocation.GameLibrary, r.Location));
        Assert.Contains(roots, r => string.Equals(r.Path, Path.Combine(_steamLib2, "steamapps", "common"), StringComparison.OrdinalIgnoreCase));
    }

    // ---------------- Kalıntı taraması: Steam oyunu ----------------

    [Fact]
    public void UninstalledSteamGame_LeftoverFolders_AreFound_BackedUp_Deleted_AndRestorable()
    {
        var steamApps = Path.Combine(_steamLib2, "steamapps");
        var gameDir = Path.Combine(steamApps, "common", "Space Miner");
        WriteFile(Path.Combine(gameDir, "saves", "slot1.sav"), "save");
        WriteFile(Path.Combine(steamApps, "shadercache", "4242", "cache.bin"), "shader");
        WriteFile(Path.Combine(steamApps, "workshop", "content", "4242", "111", "mod.pak"), "mod");

        // Hâlâ yüklü başka bir oyun: dokunulmamalı
        var otherGame = Path.Combine(steamApps, "common", "Other Game");
        WriteFile(Path.Combine(otherGame, "game.exe"));
        WriteManifest(steamApps, "777", "Other Game", "Other Game");

        var locator = CreateLocator();
        var guard = CreateGuard(locator);
        var scanner = new LeftoverScanner(guard, new FakeRegistryReader(), locator, NullCleanupLogger.Instance);

        var program = Program("Space Miner", installLocation: gameDir, registryKeyName: "Steam App 4242",
            uninstallString: "steam://uninstall/4242");
        var otherProgram = Program("Other Game", installLocation: otherGame, registryKeyName: "Steam App 777");

        var found = scanner.Scan(program, [otherProgram]);

        var game = Assert.Single(found, c => string.Equals(c.FullPath, gameDir, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(LeftoverRisk.Safe, game.Risk);
        Assert.Equal(LeftoverLocation.GameLibrary, game.Location);
        Assert.Equal("Space Miner", game.Owner);
        Assert.Contains("kurulum klasörü", game.Note, StringComparison.OrdinalIgnoreCase);

        var shader = Assert.Single(found, c => c.FullPath.EndsWith(Path.Combine("shadercache", "4242"), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(LeftoverRisk.Safe, shader.Risk);
        Assert.StartsWith("Steam", shader.Owner);
        Assert.Contains(found, c => c.FullPath.EndsWith(Path.Combine("workshop", "content", "4242"), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(found, c => c.FullPath.StartsWith(otherGame, StringComparison.OrdinalIgnoreCase));

        var backup = new BackupService(_backupRoot, guard, new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);
        var result = backup.BackupAndDelete(program.DisplayName, found.Where(c => c.Risk == LeftoverRisk.Safe).ToList());

        Assert.Equal(0, result.SkippedCount);
        Assert.False(Directory.Exists(gameDir));
        Assert.False(Directory.Exists(Path.Combine(steamApps, "shadercache", "4242")));
        Assert.True(Directory.Exists(otherGame));

        // Uygulama yeniden başlatılmış gibi YENİ bir denetçiyle geri yükleme (tek tek izinli yollar unutulmuş olur).
        var freshGuard = CreateGuard(CreateLocator());
        var restoreService = new BackupService(_backupRoot, freshGuard, new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);
        var restore = restoreService.Restore(result.BackupFolderPath);

        Assert.Equal(0, restore.FailedCount);
        Assert.True(File.Exists(Path.Combine(gameDir, "saves", "slot1.sav")));
        Assert.True(File.Exists(Path.Combine(steamApps, "shadercache", "4242", "cache.bin")));
    }

    [Fact]
    public void SteamAppData_IsNotTouched_WhenGameStillInstalledInThatLibrary()
    {
        var steamApps = Path.Combine(_steamLib2, "steamapps");
        WriteFile(Path.Combine(steamApps, "shadercache", "4242", "cache.bin"));
        WriteManifest(steamApps, "4242", "Space Miner", "Space Miner");

        var locator = CreateLocator();
        var scanner = new LeftoverScanner(CreateGuard(locator), new FakeRegistryReader(), locator, NullCleanupLogger.Instance);

        var found = scanner.Scan(Program("Space Miner", registryKeyName: "Steam App 4242"));

        Assert.DoesNotContain(found, c => c.FullPath.Contains("shadercache", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------- Kalıntı taraması: kurulum klasörü ----------------

    [Fact]
    public void InstallLocation_OutsideKnownRoots_IsFound_AndDeletableWithSameGuard()
    {
        var installDir = Path.Combine(_sandbox, "MyGamesDrive", "CoolTool");
        WriteFile(Path.Combine(installDir, "config.ini"));

        var locator = CreateLocator();
        var guard = CreateGuard(locator);
        var scanner = new LeftoverScanner(guard, new FakeRegistryReader(), locator, NullCleanupLogger.Instance);

        var found = scanner.Scan(Program("Cool Tool", installLocation: installDir));

        var candidate = Assert.Single(found);
        Assert.Equal(LeftoverRisk.Safe, candidate.Risk);
        Assert.Equal(LeftoverLocation.InstallFolder, candidate.Location);

        var backup = new BackupService(_backupRoot, guard, new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);
        var result = backup.BackupAndDelete("Cool Tool", found);

        Assert.Equal(1, result.DeletedCount);
        Assert.False(Directory.Exists(installDir));

        // Aynı oturumda geri yükleme çalışır.
        var restore = backup.Restore(result.BackupFolderPath);
        Assert.Equal(1, restore.RestoredCount);
        Assert.True(File.Exists(Path.Combine(installDir, "config.ini")));

        // Yeniden başlatmadan sonra (yeni denetçi, tek tek izin yok) da kurulum klasörü geri yüklenebilir:
        // manifest öğenin kurulum klasörü olduğunu kaydeder ve yol yapısal denetimden geçer.
        var second = backup.BackupAndDelete("Cool Tool", scanner.Scan(Program("Cool Tool", installLocation: installDir)));
        Assert.Equal(1, second.DeletedCount);

        var freshService = new BackupService(_backupRoot, CreateGuard(CreateLocator()), new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);
        var restored = freshService.Restore(second.BackupFolderPath);
        Assert.Equal(1, restored.RestoredCount);
        Assert.True(File.Exists(Path.Combine(installDir, "config.ini")));
    }

    [Fact]
    public void InstallLocation_WithMainExeStillPresent_IsUncertain()
    {
        var installDir = Path.Combine(_sandbox, "Apps", "Half Removed");
        var exe = Path.Combine(installDir, "halfremoved.exe");
        WriteFile(exe);

        var locator = CreateLocator();
        var scanner = new LeftoverScanner(CreateGuard(locator), new FakeRegistryReader(), locator, NullCleanupLogger.Instance);

        var found = scanner.Scan(Program("Half Removed", installLocation: installDir, displayIcon: exe + ",0"));

        var candidate = Assert.Single(found);
        Assert.Equal(LeftoverRisk.Uncertain, candidate.Risk);
        Assert.Contains("ana dosyası", candidate.Note);
    }

    [Fact]
    public void InstallLocation_DerivedFromUninstaller_WhenInstallLocationMissing()
    {
        var installDir = Path.Combine(_sandbox, "Apps", "Zeta Editor");
        var uninstaller = Path.Combine(installDir, "unins000.exe");
        WriteFile(uninstaller);
        WriteFile(Path.Combine(installDir, "plugins", "a.dll"));

        var locator = CreateLocator();
        var scanner = new LeftoverScanner(CreateGuard(locator), new FakeRegistryReader(), locator, NullCleanupLogger.Instance);

        var found = scanner.Scan(Program("Zeta Editor", uninstallString: $"\"{uninstaller}\" /SILENT"));

        Assert.Contains(found, c => string.Equals(c.FullPath, installDir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ExactPathGuard_RejectsDangerousInstallLocations()
    {
        var guard = CreateGuard(CreateLocator());

        Assert.False(guard.AllowExactPath(Path.GetPathRoot(_sandbox)));
        // Bir izinli kökü (AppData) içeren üst klasör asla tek başına izinli olamaz.
        Assert.False(guard.AllowExactPath(_sandbox));
        // Kara listedeki adlar
        Assert.False(guard.AllowExactPath(Path.Combine(_sandbox, "x", "Games")));
        Assert.False(guard.AllowExactPath(Path.Combine(_sandbox, "x", "Windows Defender")));
        Assert.False(guard.AllowExactPath(Path.Combine(_sandbox, "x", "Microsoft", "Edge")));
        // Normal bir program klasörü kabul edilir
        Assert.True(guard.AllowExactPath(Path.Combine(_sandbox, "x", "Cool Tool")));
    }

    [Fact]
    public void DocumentsRoot_Candidates_AreNeverPreselected()
    {
        var documents = Path.Combine(_sandbox, "Documents");
        var appDocs = Path.Combine(documents, "Cool Tool");
        WriteFile(Path.Combine(appDocs, "settings.json"));

        var locator = CreateLocator();
        var guard = CreateGuard(locator, new LeftoverRoot(documents, LeftoverLocation.Documents));
        var scanner = new LeftoverScanner(guard, new FakeRegistryReader(), locator, NullCleanupLogger.Instance);

        var found = scanner.Scan(Program("Cool Tool"));

        var candidate = Assert.Single(found);
        Assert.Equal(LeftoverLocation.Documents, candidate.Location);
        Assert.Equal(LeftoverRisk.Uncertain, candidate.Risk);
        Assert.Contains("Belgeler", candidate.Note);
    }

    [Fact]
    public void ProgramFilesLikeRoot_IsScanned_ButSharedFoldersAreIgnored()
    {
        var programFiles = Path.Combine(_sandbox, "Program Files");
        WriteFile(Path.Combine(programFiles, "Cool Tool", "leftover.log"));
        WriteFile(Path.Combine(programFiles, "Common Files", "Cool Tool", "x.dll"));

        var locator = CreateLocator();
        var guard = CreateGuard(locator, new LeftoverRoot(programFiles, LeftoverLocation.ProgramFiles));
        var scanner = new LeftoverScanner(guard, new FakeRegistryReader(), locator, NullCleanupLogger.Instance);

        var found = scanner.Scan(Program("Cool Tool"));

        var candidate = Assert.Single(found);
        Assert.Equal(Path.Combine(programFiles, "Cool Tool"), candidate.FullPath);
        Assert.Equal(LeftoverLocation.ProgramFiles, candidate.Location);
        Assert.False(guard.IsAllowedFileSystemPath(Path.Combine(programFiles, "Common Files")));
    }

    // ---------------- Belgeler ve oyun klasörleri (sahipsiz) ----------------

    [Fact]
    public void OrphanScan_FindsSteamCommonFoldersWithoutManifest_AndShaderCacheOfUninstalledApps()
    {
        var steamApps = Path.Combine(_steamLib2, "steamapps");
        WriteFile(Path.Combine(steamApps, "common", "Installed Game", "game.exe"));
        WriteManifest(steamApps, "10", "Installed Game", "Installed Game");
        WriteFile(Path.Combine(steamApps, "common", "Old Game", "saves", "a.sav"));
        WriteFile(Path.Combine(steamApps, "common", "Forgotten Shooter", "cfg.ini"));
        WriteFile(Path.Combine(steamApps, "shadercache", "10", "x.bin"));
        WriteFile(Path.Combine(steamApps, "shadercache", "99", "x.bin"));

        var locator = CreateLocator();
        var guard = CreateGuard(locator);
        var scanner = new OrphanDataScanner(guard, locator, documentsRoots: [], gameDataRoots: [], logger: NullCleanupLogger.Instance);

        var history = new List<UninstalledProgramRecord> { new("Old Game", "", "", DateTime.UtcNow.AddDays(-2)) };
        var items = scanner.Scan([], history);

        Assert.DoesNotContain(items, i => i.FullPath.Contains("Installed Game"));
        Assert.DoesNotContain(items, i => i.FullPath.EndsWith(Path.Combine("shadercache", "10")));

        var oldGame = Assert.Single(items, i => i.FullPath.EndsWith("Old Game"));
        Assert.Equal("Old Game", oldGame.OwnerName);
        Assert.Equal(LeftoverRisk.Safe, oldGame.Risk);
        Assert.Equal(OrphanCategory.GameLibrary, oldGame.Category);
        Assert.Contains("appmanifest", oldGame.Reason);

        var unknown = Assert.Single(items, i => i.FullPath.EndsWith("Forgotten Shooter"));
        Assert.Equal(LeftoverRisk.Uncertain, unknown.Risk);
        Assert.Contains("Forgotten Shooter", unknown.OwnerName);

        Assert.Single(items, i => i.FullPath.EndsWith(Path.Combine("shadercache", "99")));

        // Silme: aynı denetçiyle yedekli silme çalışır
        var backup = new BackupService(_backupRoot, guard, new FakeRegistryBackupOperations(), NullCleanupLogger.Instance);
        var result = backup.BackupAndDelete("Belgeler ve oyun klasörleri", items.Select(i => i.ToCandidate()).ToList());
        Assert.Equal(0, result.SkippedCount);
        Assert.True(Directory.Exists(Path.Combine(steamApps, "common", "Installed Game")));
        Assert.False(Directory.Exists(Path.Combine(steamApps, "common", "Old Game")));
    }

    [Fact]
    public void OrphanScan_Documents_OnlyHistoryMatches_GameData_ShowsUnknownGames_AndSkipsInstalled()
    {
        var documents = Path.Combine(_sandbox, "Documents");
        var myGames = Path.Combine(documents, "My Games");
        WriteFile(Path.Combine(documents, "Cool Tool", "projects", "p1.cfg"));   // kaldırılmış (geçmişte var)
        WriteFile(Path.Combine(documents, "Tax Returns 2025", "a.pdf"));        // kullanıcının kendi klasörü
        WriteFile(Path.Combine(documents, "Photo Studio", "presets.xml"));      // hâlâ yüklü
        WriteFile(Path.Combine(myGames, "Dragon Saga", "save.dat"));            // eşleşmeyen oyun
        WriteFile(Path.Combine(myGames, "Racing Club", "settings.ini"));        // hâlâ yüklü oyun

        var locator = CreateLocator();
        var guard = CreateGuard(locator,
            new LeftoverRoot(documents, LeftoverLocation.Documents),
            new LeftoverRoot(myGames, LeftoverLocation.Documents));
        var scanner = new OrphanDataScanner(guard, locator, [documents], [myGames], NullCleanupLogger.Instance);

        var installed = new List<InstalledProgram>
        {
            Program("Photo Studio Pro 2024"),
            Program("Racing Club", publisher: "Speedy Games")
        };
        var history = new List<UninstalledProgramRecord> { new("Cool Tool", "", "", new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)) };

        var items = scanner.Scan(installed, history);

        var cool = Assert.Single(items, i => i.FullPath.EndsWith("Cool Tool"));
        Assert.Equal("Cool Tool", cool.OwnerName);
        Assert.Equal(OrphanCategory.Documents, cool.Category);
        Assert.Equal(LeftoverRisk.Uncertain, cool.Risk);
        Assert.Contains("kaldırıldı", cool.Reason);

        var dragon = Assert.Single(items, i => i.FullPath.EndsWith("Dragon Saga"));
        Assert.Equal(LeftoverRisk.Uncertain, dragon.Risk);
        Assert.Contains("My Games", dragon.Reason);

        Assert.DoesNotContain(items, i => i.FullPath.Contains("Tax Returns"));
        Assert.DoesNotContain(items, i => i.FullPath.Contains("Photo Studio"));
        Assert.DoesNotContain(items, i => i.FullPath.Contains("Racing Club"));
        Assert.DoesNotContain(items, i => string.Equals(i.FullPath, myGames, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OrphanScan_Epic_ReportsFoldersWithoutManifest()
    {
        var epicManifests = Path.Combine(_sandbox, "EpicManifests");
        var epicLib = Path.Combine(_sandbox, "Epic Library");
        var installed = Path.Combine(epicLib, "Live Game");
        Directory.CreateDirectory(epicManifests);
        WriteFile(Path.Combine(installed, "live.exe"));
        WriteFile(Path.Combine(epicLib, "Gone Game", "left.pak"));
        WriteFile(Path.Combine(epicLib, "Launcher", "x.dll"));
        File.WriteAllText(Path.Combine(epicManifests, "abc.item"),
            $$"""{ "DisplayName": "Live Game", "InstallLocation": "{{installed.Replace(@"\", @"\\")}}" }""");

        var locator = CreateLocator(epicManifests);
        var guard = CreateGuard(locator);
        var scanner = new OrphanDataScanner(guard, locator, [], [], NullCleanupLogger.Instance);

        var items = scanner.Scan([], []);

        var gone = Assert.Single(items);
        Assert.EndsWith("Gone Game", gone.FullPath);
        Assert.Equal(OrphanCategory.GameLibrary, gone.Category);
        Assert.Contains("Epic", gone.OwnerName);
    }

    [Fact]
    public void UninstallHistory_RoundTrips_AndDeduplicates()
    {
        var path = Path.Combine(_sandbox, "history.json");
        var history = new UninstallHistoryService(path, NullCleanupLogger.Instance);

        history.Record(Program("Cool Tool", installLocation: @"C:\Apps\CoolTool"));
        history.Record(Program("Cool Tool"));
        history.Record(Program("Space Miner"));

        var loaded = new UninstallHistoryService(path, NullCleanupLogger.Instance).Load();
        Assert.Equal(2, loaded.Count);
        Assert.Contains(loaded, r => r.DisplayName == "Space Miner");

        File.WriteAllText(path, "{ bozuk");
        Assert.Empty(new UninstallHistoryService(path, NullCleanupLogger.Instance).Load());
    }
}
