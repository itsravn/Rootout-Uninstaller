using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;

namespace Rootout.Core.Uninstall;

public enum ElevatedJobKind
{
    /// <summary>Normal süreçte izin hatasıyla atlanan kalıntıları yedekleyip siler.</summary>
    DeleteLeftovers,

    /// <summary>Korumalı depodaki (%ProgramData%\Rootout\backup) bir yedeği geri yükler.</summary>
    RestoreBackup,

    /// <summary>Korumalı depodaki bir yedeği siler.</summary>
    DeleteBackup
}

/// <summary>Yönetici izniyle yapılacak iş. Yedekler her zaman korumalı depoya yazılır; iş dosyası yedek yeri seçemez.</summary>
/// <param name="BackupFolderPath">Yalnızca geri yükleme / yedek silme işlerinde: korumalı depodaki yedek klasörü.</param>
public sealed record ElevatedDeleteJob(
    string ProgramName,
    BackupMode Mode,
    IReadOnlyList<LeftoverCandidate> Items,
    ElevatedJobKind Kind = ElevatedJobKind.DeleteLeftovers,
    string BackupFolderPath = "",
    DateTime CreatedAtUtc = default);

public sealed record ElevatedDeleteJobResult(
    LeftoverDeleteResult? Result,
    string Error = "",
    BackupRestoreResult? Restore = null,
    bool BackupDeleted = false);

/// <summary>
/// İsteğe bağlı yönetici yetkisi. Uygulama her zaman <c>asInvoker</c> açılır; kullanıcı yalnızca
/// "Yönetici izniyle sil/geri yükle" düğmesine bastığında aynı EXE "runas" ile ve arayüz açmadan yeniden başlatılır.
/// Güvenlik:
/// 1) İş dosyasının SHA-256 özeti komut satırıyla geçer; yükseltilmiş süreç dosyayı BİR KEZ okur, özeti doğrular ve
///    aynı baytlardan çözer (UAC penceresi açıkken dosyanın değiştirilmesi işe yaramaz).
/// 2) İş dosyası yalnızca "…\Rootout\jobs\yyyyMMdd_HHmmss_&lt;guid&gt;.json" biçiminde olabilir ve 15 dakikadan eski olamaz.
/// 3) Yükseltilmiş süreç kullanıcının yazabildiği hiçbir yere yazmaz: yedek, sonuç ve günlükler korumalı depoya gider.
/// 4) Her öğe yükseltilmiş süreçte kendi <see cref="LeftoverSafetyGuard"/> örneğiyle, sıkı junction denetimiyle yeniden
///    doğrulanır; yalnızca gerçekten yönetici yetkisi gerektiren öğeler (HKLM, Program Files, ProgramData, kurulum
///    klasörü, ortak kısayollar) işlenir. HKCU anahtarları asla işlenmez (başka bir yönetici hesabıyla yükseltilince
///    HKCU o hesabın kovanıdır).
/// </summary>
public static partial class ElevationService
{
    public const string JobArgument = "--elevated-delete-job";
    private const int ErrorCancelledByUser = 1223;
    private static readonly TimeSpan MaxJobAge = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ResultRetention = TimeSpan.FromDays(1);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Süreç yönetici olarak mı çalışıyor? (Windows dışında veya hata durumunda false.)</summary>
    public static bool IsProcessElevated()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Komut satırı yönetici iş çağrısı mı? (Bu durumda uygulama arayüz, ayar ve veri taşıma yapmaz.)</summary>
    public static bool IsElevatedJobInvocation(IReadOnlyList<string> args)
        => args.Any(a => string.Equals(a, JobArgument, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Atlanan öğe büyük olasılıkla yönetici yetkisi yüzünden mi atlandı? HKLM anahtarları; Program Files,
    /// ProgramData ve ortak masaüstü altındaki yollar; kurulum klasörleri.
    /// </summary>
    public static bool NeedsElevation(LeftoverCandidate candidate, IEnumerable<string>? protectedRoots = null)
    {
        if (candidate.Kind == LeftoverKind.RegistryKey)
        {
            return candidate.FullPath.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase);
        }

        if (candidate.Location is LeftoverLocation.ProgramFiles or LeftoverLocation.ProgramData or LeftoverLocation.InstallFolder)
        {
            return true;
        }

        var roots = protectedRoots ?? GetMachineWideRoots();
        string normalized;
        try
        {
            normalized = Path.GetFullPath(candidate.FullPath).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        return roots.Any(r => normalized.StartsWith(r.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<string> GetMachineWideRoots()
    {
        return new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
            }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Yönetici izniyle yeniden denenecek öğeler: atlananlardan hâlâ var olan ve yetki gerektirenler.</summary>
    public static IReadOnlyList<LeftoverCandidate> SelectRetryCandidates(
        IEnumerable<LeftoverCandidate> skipped,
        Func<LeftoverCandidate, bool>? stillExists = null)
    {
        stillExists ??= DefaultStillExists;
        return skipped
            .Where(c => NeedsElevation(c))
            .Where(stillExists)
            .GroupBy(c => c.FullPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    public static string GetDefaultJobsDirectory() => Path.Combine(AppInfo.DataDirectory, "jobs");

    /// <summary>İşi yazar; dosya yolu ve içeriğin SHA-256 özeti (küçük harf onaltılık) döner.</summary>
    public static (string Path, string Sha256) WriteJob(ElevatedDeleteJob job, string? jobsDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(jobsDirectory) ? GetDefaultJobsDirectory() : jobsDirectory;
        Directory.CreateDirectory(dir);
        var stamped = job.CreatedAtUtc == default ? job with { CreatedAtUtc = DateTime.UtcNow } : job;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(stamped, JsonOptions);
        var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.json");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
        }

        return (path, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    /// <summary>
    /// İş dosyasını doğrulayarak okur: yol biçimi, junction olmaması, boyut, SHA-256 özeti ve yaş.
    /// Dosya bir kez okunur; doğrulanan baytlar çözülür. Hata durumunda null ve hata kodu döner.
    /// </summary>
    public static ElevatedDeleteJob? ReadVerifiedJob(string jobPath, string expectedSha256, out string error, DateTime? nowUtc = null)
    {
        error = string.Empty;
        if (!IsValidJobPath(jobPath))
        {
            error = "InvalidJobPath";
            return null;
        }

        if (string.IsNullOrWhiteSpace(expectedSha256) || !Sha256Regex().IsMatch(expectedSha256))
        {
            error = "MissingJobHash";
            return null;
        }

        byte[] bytes;
        try
        {
            using var stream = new FileStream(jobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 16 * 1024 * 1024)
            {
                error = "JobTooLarge";
                return null;
            }

            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch
        {
            error = "JobUnreadable";
            return null;
        }

        var actual = SHA256.HashData(bytes);
        byte[] expected;
        try
        {
            expected = Convert.FromHexString(expectedSha256);
        }
        catch
        {
            error = "MissingJobHash";
            return null;
        }

        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
        {
            error = "JobHashMismatch";
            return null;
        }

        ElevatedDeleteJob? job;
        try
        {
            job = JsonSerializer.Deserialize<ElevatedDeleteJob>(bytes, JsonOptions);
        }
        catch
        {
            error = "InvalidJobFile";
            return null;
        }

        if (job is null || job.Items is null)
        {
            error = "InvalidJobFile";
            return null;
        }

        var now = nowUtc ?? DateTime.UtcNow;
        if (job.CreatedAtUtc == default || job.CreatedAtUtc > now.AddMinutes(1) || now - job.CreatedAtUtc > MaxJobAge)
        {
            error = "JobExpired";
            return null;
        }

        return job;
    }

    /// <summary>"…\Rootout\jobs\yyyyMMdd_HHmmss_&lt;32 onaltılık&gt;.json", tam yol, yolda junction yok.</summary>
    public static bool IsValidJobPath(string? jobPath)
    {
        if (string.IsNullOrWhiteSpace(jobPath))
        {
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(jobPath))
            {
                return false;
            }

            var full = Path.GetFullPath(jobPath);
            if (!string.Equals(full, jobPath, StringComparison.OrdinalIgnoreCase) || !JobFileNameRegex().IsMatch(Path.GetFileName(full)))
            {
                return false;
            }

            var jobsDir = Path.GetDirectoryName(full);
            var dataDir = Path.GetDirectoryName(jobsDir);
            if (!string.Equals(Path.GetFileName(jobsDir), "jobs", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(dataDir), AppInfo.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return File.Exists(full) && !LeftoverSafetyGuard.HasReparsePointInChain(full);
        }
        catch
        {
            return false;
        }
    }

    public static string GetJobId(string jobPath) => Path.GetFileNameWithoutExtension(jobPath);

    public static string GetResultPath(ProtectedStore store, string jobPath) => Path.Combine(store.ResultsDirectory, GetJobId(jobPath) + ".json");

    /// <summary>
    /// Normal (yükseltilmemiş) süreçten çağrılır: iş dosyasını yazar, aynı EXE'yi "runas" ile başlatır, bitmesini bekler.
    /// Kullanıcı UAC istemini reddederse null döner.
    /// </summary>
    public static async Task<ElevatedDeleteJobResult?> RunElevatedAsync(
        ElevatedDeleteJob job,
        CancellationToken cancellationToken = default,
        ICleanupLogger? logger = null,
        ProtectedStore? store = null)
    {
        logger ??= new FileCleanupLogger();
        store ??= ProtectedStore.Default;
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return new ElevatedDeleteJobResult(null, "ProcessPathUnavailable");
        }

        var (jobPath, hash) = WriteJob(job);
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            };
            startInfo.ArgumentList.Add(JobArgument);
            startInfo.ArgumentList.Add(jobPath);
            startInfo.ArgumentList.Add(hash);

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return new ElevatedDeleteJobResult(null, "ProcessStartReturnedNull");
            }

            await process.WaitForExitAsync(cancellationToken);
            return ReadResult(store, jobPath) ?? new ElevatedDeleteJobResult(null, $"NoResult (exit {process.ExitCode})");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelledByUser)
        {
            logger.LogSkipped("Elevation", "UAC", jobPath, "UserCancelled");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogSkipped("Elevation", "Run", jobPath, ex.GetType().Name);
            return new ElevatedDeleteJobResult(null, ex.GetType().Name);
        }
        finally
        {
            TryDelete(jobPath);
        }
    }

    /// <summary>
    /// Yükseltilmiş süreçte çalışır (App başlangıcında <see cref="JobArgument"/> görülünce). Sonucu korumalı depoya yazar.
    /// Dönüş: süreç çıkış kodu.
    /// </summary>
    public static int RunJobFile(IReadOnlyList<string> args, Func<string, string, bool>? confirm)
    {
        var index = args.ToList().FindIndex(a => string.Equals(a, JobArgument, StringComparison.OrdinalIgnoreCase));
        var jobPath = index >= 0 && index + 1 < args.Count ? args[index + 1] : string.Empty;
        var hash = index >= 0 && index + 2 < args.Count ? args[index + 2] : string.Empty;

        // Geçersiz iş yolu: sonuç dosyasının adı da ondan türetildiği için hiçbir şey yazılmaz.
        if (!IsValidJobPath(jobPath))
        {
            return 1;
        }

        if (!IsProcessElevated())
        {
            return 3;
        }

        var store = ProtectedStore.Default;
        if (!store.TryEnsureSecured())
        {
            return 4;
        }

        var logger = new FileCleanupLogger(store.LogsDirectory);
        CleanupOldResults(store);

        ElevatedDeleteJobResult result;
        var job = ReadVerifiedJob(jobPath, hash, out var error);
        if (job is null)
        {
            logger.LogSkipped("Elevation", "ReadJob", jobPath, error);
            result = new ElevatedDeleteJobResult(null, error);
        }
        else if (!IsConfirmed(job, store, confirm))
        {
            // İkinci onay: UAC'yi onaylamak yetmez. Aynı kullanıcıyla çalışan başka bir program yardımcıyı kendi işiyle
            // başlatmış olabilir; yükseltilmiş pencereye düşük yetkili süreç tıklama gönderemez (UIPI).
            logger.LogSkipped("Elevation", "Confirm", jobPath, "UserDeclined");
            result = new ElevatedDeleteJobResult(null, UserDeclinedError);
        }
        else
        {
            var guard = new LeftoverSafetyGuard(LeftoverSafetyGuard.GetDefaultRoots(new GameLibraryLocator()))
            {
                StrictReparseChecks = true
            };
            result = Execute(job, guard, store, registryBackup: null, logger: logger);
        }

        try
        {
            var resultPath = GetResultPath(store, jobPath);
            using var stream = new FileStream(resultPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, result, JsonOptions);
        }
        catch
        {
            return 2;
        }

        return result.Error.Length == 0 ? 0 : 1;
    }

    /// <summary>
    /// İşi yürütür (testler doğrudan çağırır). Yedekler yalnızca <paramref name="store"/> içine yazılır.
    /// </summary>
    public static ElevatedDeleteJobResult Execute(
        ElevatedDeleteJob job,
        LeftoverSafetyGuard guard,
        ProtectedStore store,
        IRegistryBackupOperations? registryBackup = null,
        ICleanupLogger? logger = null,
        IEnumerable<string>? machineWideRoots = null,
        Func<string, bool>? isTrustedOwner = null)
    {
        logger ??= new FileCleanupLogger(store.LogsDirectory);
        try
        {
            switch (job.Kind)
            {
                case ElevatedJobKind.DeleteLeftovers:
                    return ExecuteDelete(job, guard, store, registryBackup, logger, machineWideRoots);

                case ElevatedJobKind.RestoreBackup:
                case ElevatedJobKind.DeleteBackup:
                {
                    if (!store.IsTrustedBackupFolder(job.BackupFolderPath, isTrustedOwner))
                    {
                        logger.LogSkipped("Elevation", job.Kind.ToString(), job.BackupFolderPath, "UntrustedBackupFolder");
                        return new ElevatedDeleteJobResult(null, "UntrustedBackupFolder");
                    }

                    var backups = new BackupService(store.BackupDirectory, guard, registryBackup, logger);
                    return job.Kind == ElevatedJobKind.RestoreBackup
                        ? new ElevatedDeleteJobResult(null, Restore: backups.Restore(job.BackupFolderPath))
                        : new ElevatedDeleteJobResult(null, BackupDeleted: backups.DeleteBackup(job.BackupFolderPath));
                }

                default:
                    return new ElevatedDeleteJobResult(null, "UnknownJobKind");
            }
        }
        catch (Exception ex)
        {
            logger.LogSkipped("Elevation", "Execute", job.Kind.ToString(), ex.GetType().Name);
            return new ElevatedDeleteJobResult(null, ex.GetType().Name);
        }
    }

    private static ElevatedDeleteJobResult ExecuteDelete(
        ElevatedDeleteJob job,
        LeftoverSafetyGuard guard,
        ProtectedStore store,
        IRegistryBackupOperations? registryBackup,
        ICleanupLogger logger,
        IEnumerable<string>? machineWideRoots)
    {
        if (job.Items.Count == 0)
        {
            return new ElevatedDeleteJobResult(new LeftoverDeleteResult(string.Empty, 0, 0, 0));
        }

        var roots = (machineWideRoots ?? GetMachineWideRoots()).ToList();
        var accepted = new List<LeftoverCandidate>();
        var rejected = new List<LeftoverCandidate>();
        foreach (var item in job.Items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.FullPath))
            {
                continue;
            }

            // Yalnızca gerçekten yönetici gerektiren öğeler; HKCU asla (yükselten hesap farklı olabilir).
            var ok = item.Kind == LeftoverKind.RegistryKey
                ? item.FullPath.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase)
                : NeedsElevation(item, roots);
            if (!ok)
            {
                logger.LogSkipped("Elevation", "Filter", item.FullPath, "NotAnElevationItem");
                rejected.Add(item);
                continue;
            }

            switch (item.Location)
            {
                case LeftoverLocation.InstallFolder when item.Kind == LeftoverKind.Folder:
                case LeftoverLocation.GameLibrary when item.Kind == LeftoverKind.Folder:
                    guard.AllowExactPath(item.FullPath);
                    break;
                case LeftoverLocation.UninstallEntry when item.Kind == LeftoverKind.RegistryKey:
                    guard.AllowUninstallEntry(item.FullPath);
                    break;
                case LeftoverLocation.Shortcut when item.Kind == LeftoverKind.File:
                    guard.AllowShortcut(item.FullPath);
                    break;
            }

            accepted.Add(item);
        }

        var backups = new BackupService(store.BackupDirectory, guard, registryBackup, logger);
        var name = string.IsNullOrWhiteSpace(job.ProgramName) ? "Elevated" : job.ProgramName;
        var result = accepted.Count == 0
            ? new LeftoverDeleteResult(string.Empty, 0, 0, 0)
            : backups.BackupAndDelete(name, accepted, default, null, job.Mode);

        if (rejected.Count > 0)
        {
            result = result with
            {
                SkippedCount = result.SkippedCount + rejected.Count,
                SkippedItems = result.Skipped.Concat(rejected).ToList()
            };
        }

        return new ElevatedDeleteJobResult(result);
    }

    public const string UserDeclinedError = "UserDeclined";

    /// <summary>Onay işlevi yoksa veya hata verirse iş YAPILMAZ (güvenli varsayılan).</summary>
    public static bool IsConfirmed(ElevatedDeleteJob job, ProtectedStore store, Func<string, string, bool>? confirm)
    {
        if (confirm is null)
        {
            return false;
        }

        try
        {
            return confirm(LocalizationService.Get("Elevation.ConfirmTitle"), BuildConfirmationText(job, store));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Yükseltilmiş süreçteki onay penceresinin metni: ne yapılacağı ve GERÇEK yollar (program adı iş dosyasından
    /// geldiği için tek başına güvenilmez). Geri yüklemede yollar korumalı depodaki manifest'ten okunur.
    /// </summary>
    public static string BuildConfirmationText(ElevatedDeleteJob job, ProtectedStore store, int maxItems = 12)
    {
        var sb = new System.Text.StringBuilder();
        IReadOnlyList<string> paths;
        switch (job.Kind)
        {
            case ElevatedJobKind.DeleteLeftovers:
                paths = job.Items.Where(i => i is not null).Select(i => i.FullPath).ToList();
                sb.AppendLine(LocalizationService.Format("Elevation.ConfirmDelete", paths.Count));
                break;

            case ElevatedJobKind.RestoreBackup:
                paths = ReadManifestPaths(job.BackupFolderPath);
                sb.AppendLine(LocalizationService.Format("Elevation.ConfirmRestore", paths.Count));
                sb.AppendLine(job.BackupFolderPath);
                sb.AppendLine();
                break;

            default:
                paths = [];
                sb.AppendLine(LocalizationService.Get("Elevation.ConfirmDeleteBackup"));
                sb.AppendLine(job.BackupFolderPath);
                break;
        }

        foreach (var path in paths.Take(maxItems))
        {
            sb.Append("• ").AppendLine(path);
        }

        if (paths.Count > maxItems)
        {
            sb.AppendLine(LocalizationService.Format("Elevation.ConfirmMore", paths.Count - maxItems));
        }

        if (job.Kind == ElevatedJobKind.DeleteLeftovers && job.Mode == BackupMode.Off)
        {
            sb.AppendLine().AppendLine(LocalizationService.Get("Elevation.ConfirmNoBackup"));
        }

        sb.AppendLine().Append(LocalizationService.Get("Elevation.ConfirmQuestion"));
        return sb.ToString();
    }

    private static IReadOnlyList<string> ReadManifestPaths(string backupFolderPath)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(Path.Combine(backupFolderPath, "manifest.json")));
            return manifest?.Items?.Select(i => i.OriginalPath).ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static ElevatedDeleteJobResult? ReadResult(ProtectedStore store, string jobPath)
    {
        try
        {
            var resultPath = GetResultPath(store, jobPath);
            if (!File.Exists(resultPath) || LeftoverSafetyGuard.HasReparsePointInChain(resultPath) || !ProtectedStore.IsTrustedOwner(resultPath))
            {
                return null;
            }

            return JsonSerializer.Deserialize<ElevatedDeleteJobResult>(File.ReadAllText(resultPath), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void CleanupOldResults(ProtectedStore store)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(store.ResultsDirectory, "*.json"))
            {
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) == 0 && DateTime.UtcNow - info.LastWriteTimeUtc > ResultRetention)
                {
                    info.Delete();
                }
            }
        }
        catch
        {
        }
    }

    private static bool DefaultStillExists(LeftoverCandidate candidate)
    {
        try
        {
            return candidate.Kind switch
            {
                LeftoverKind.Folder => Directory.Exists(candidate.FullPath),
                LeftoverKind.File => File.Exists(candidate.FullPath),
                _ => true
            };
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    [GeneratedRegex(@"^\d{8}_\d{6}_[0-9a-f]{32}\.json$", RegexOptions.IgnoreCase)]
    private static partial Regex JobFileNameRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Regex();
}
