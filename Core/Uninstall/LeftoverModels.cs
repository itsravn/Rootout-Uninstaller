namespace Rootout.Core.Uninstall;

public enum LeftoverKind
{
    Folder,
    File,
    RegistryKey
}

public enum LeftoverRisk
{
    Safe,
    Uncertain
}

/// <summary>Kalıntının bulunduğu konum türü (arayüzde "nerede / neden" bilgisini göstermek için).</summary>
public enum LeftoverLocation
{
    UserAppData,
    Registry,
    InstallFolder,
    ProgramFiles,
    ProgramData,
    GameLibrary,
    Documents,

    /// <summary>Programlar listesindeki kaydı (…\CurrentVersion\Uninstall\&lt;anahtar&gt;). Yalnızca zorla kaldırmada.</summary>
    UninstallEntry,

    /// <summary>Başlat menüsü / masaüstü kısayolu (.lnk/.url). Yalnızca zorla kaldırmada.</summary>
    Shortcut
}

/// <param name="Note">Neden aday olduğu / neden "Emin değilim" sayıldığı (insan okunur).</param>
/// <param name="Owner">Kalıntının bağlı olduğu program veya platform (ör. "Steam", program adı).</param>
public sealed record LeftoverCandidate(
    LeftoverKind Kind,
    string FullPath,
    long SizeBytes,
    LeftoverRisk Risk,
    string Note = "",
    string Owner = "",
    LeftoverLocation Location = LeftoverLocation.UserAppData);

/// <summary>Taranacak/silinebilecek kök klasör ve türü.</summary>
public sealed record LeftoverRoot(string Path, LeftoverLocation Location);

public sealed record BackupManifestItem(
    string OriginalPath,
    string BackupRelativePath,
    LeftoverKind Kind,
    long SizeBytes,
    bool IsPartial = false,
    LeftoverLocation? Location = null);

public sealed record BackupManifest(
    string ProgramName,
    DateTime CreatedAtUtc,
    IReadOnlyList<BackupManifestItem> Items);

public sealed record LeftoverDeleteResult(
    string BackupFolderPath,
    long CleanedBytes,
    int DeletedCount,
    int SkippedCount,
    int DeletedWithoutBackupCount = 0,
    IReadOnlyList<LeftoverCandidate>? SkippedItems = null)
{
    /// <summary>Atlanan öğeler (izin hatası, kilitli dosya, denetçi reddi…). Yönetici izniyle yeniden denemek için kullanılır.</summary>
    public IReadOnlyList<LeftoverCandidate> Skipped => SkippedItems ?? [];
}

public sealed record BackupRestoreResult(
    int RestoredCount,
    int SkippedConflictCount,
    int FailedCount);

public sealed record BackupEntry(
    string FolderPath,
    string FolderName,
    string ProgramName,
    DateTime CreatedAtUtc,
    int ItemCount,
    long TotalBytes,
    bool IsCorrupt,
    bool IsProtected = false);
