using Rootout.Core;
using Rootout.Core.Uninstall;

namespace Rootout.ViewModels;

/// <summary>
/// Kalıntı tarama, yedekleme ve sahipsiz klasör taraması için ortak servisler.
/// Hepsi AYNI <see cref="LeftoverSafetyGuard"/> örneğini paylaşır: tarayıcının tek tek izin verdiği yollar
/// (ör. D:\Oyunlar\X kurulum klasörü) yedekleme/silme sırasında da tanınır.
/// </summary>
internal static class UninstallServices
{
    public static GameLibraryLocator GameLibraries { get; } = new();

    public static LeftoverSafetyGuard Guard { get; } = new(LeftoverSafetyGuard.GetDefaultRoots(GameLibraries));

    public static LeftoverScanner Scanner { get; } = new(Guard, gameLibraries: GameLibraries);

    // Eski addan (cbaUninstaller) taşınamayan yedekler de Geri alma sayfasında görünsün.
    public static BackupService Backups { get; } = new(safetyGuard: Guard, additionalBackupRoots: [AppInfo.LegacyBackupDirectory],
        protectedStore: ProtectedStore.Default);

    public static UninstallHistoryService History { get; } = new();

    public static OrphanDataScanner Orphans { get; } = new(Guard, GameLibraries);

    public static UninstallerRunner Uninstaller { get; } = new();

    public static BatchUninstallService Batch { get; } = new(Uninstaller);

    public static ForcedUninstallService Forced { get; } = new(Guard, Scanner);
}
