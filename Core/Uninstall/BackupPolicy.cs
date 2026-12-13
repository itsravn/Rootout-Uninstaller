using System.Text.Json.Serialization;

namespace Rootout.Core.Uninstall;

/// <summary>Silmeden önce yedek alma davranışı (Ayarlar'dan seçilir).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BackupMode
{
    /// <summary>Yalnızca kritik öğeler yedeklenir (varsayılan).</summary>
    Smart,

    /// <summary>Her şey yedeklenir (eski davranış).</summary>
    Always,

    /// <summary>Hiçbir şey yedeklenmez; silinenler geri alınamaz.</summary>
    Off
}

/// <summary>
/// "Akıllı yedekleme" kuralları: geri gelmesi zor ve küçük olan (kayıt anahtarları, ayar/kayıt dosyaları,
/// Belgeler'deki kullanıcı verileri) yedeklenir; yeniden indirilebilen veya kendiliğinden yeniden oluşan büyük
/// veriler (oyun/kurulum klasörleri, önbellekler, günlükler) yedeklenmeden silinir.
/// </summary>
public static class BackupPolicy
{
    /// <summary>Tek dosyalar bu boyuta kadar yedeklenir.</summary>
    public const long SmallFileLimitBytes = 50L * 1024 * 1024;

    /// <summary>AppData / ProgramData ayar klasörleri bu boyuta kadar yedeklenir.</summary>
    public const long ConfigFolderLimitBytes = 200L * 1024 * 1024;

    /// <summary>Belgeler / oyun kayıtları (kullanıcı verisi) bu boyuta kadar yedeklenir.</summary>
    public const long UserDataFolderLimitBytes = 1024L * 1024 * 1024;

    // Kendiliğinden yeniden oluşan veya yeniden indirilebilen klasör adları (yol parçası olarak aranır).
    private static readonly string[] DisposableNames =
    [
        "cache", "caches", "shadercache", "gpucache", "code cache", "temp", "tmp", "logs", "log",
        "crashdumps", "crashes", "crashpad", "dumps", "downloading", "workshop", "webcache"
    ];

    public static bool ShouldBackup(LeftoverCandidate candidate, BackupMode mode)
    {
        switch (mode)
        {
            case BackupMode.Off:
                return false;
            case BackupMode.Always:
                return true;
        }

        // Kayıt anahtarları küçük ve elle geri kurulamaz: her zaman yedekle.
        if (candidate.Kind == LeftoverKind.RegistryKey)
        {
            return true;
        }

        if (IsDisposable(candidate.FullPath))
        {
            return false;
        }

        // Oyun kütüphanesi ve kurulum klasörleri programla birlikte yeniden indirilebilir/kurulabilir.
        if (candidate.Location is LeftoverLocation.GameLibrary or LeftoverLocation.InstallFolder or LeftoverLocation.ProgramFiles)
        {
            return false;
        }

        if (candidate.Kind == LeftoverKind.File)
        {
            return candidate.SizeBytes <= SmallFileLimitBytes;
        }

        var limit = candidate.Location == LeftoverLocation.Documents
            ? UserDataFolderLimitBytes
            : ConfigFolderLimitBytes;
        return candidate.SizeBytes <= limit;
    }

    /// <summary>Yolun herhangi bir parçası önbellek/geçici/günlük klasörü mü?</summary>
    public static bool IsDisposable(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var parts = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(p => DisposableNames.Contains(p.Trim(), StringComparer.OrdinalIgnoreCase));
    }
}
