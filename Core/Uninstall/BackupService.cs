using System.Text.Json;
using Rootout.Core.Cleanup;

namespace Rootout.Core.Uninstall;

public sealed class BackupService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly EnumerationOptions SafeCopyOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    // Yedek kopyası için: erişilemeyen öğe sessizce atlanmaz, hata verir (eksik yedekle silme yapılmasın).
    private static readonly EnumerationOptions StrictCopyOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private const string ManifestFileName = "manifest.json";

    private readonly string _backupRootDirectory;
    private readonly IReadOnlyList<string> _additionalBackupRoots;
    private readonly LeftoverSafetyGuard _guard;
    private readonly IRegistryBackupOperations _registryBackup;
    private readonly ICleanupLogger _logger;
    private readonly ProtectedStore? _protectedStore;
    private readonly Func<string, bool> _isTrustedProtectedBackup;

    public BackupService(
        string? backupRootDirectory = null,
        LeftoverSafetyGuard? safetyGuard = null,
        IRegistryBackupOperations? registryBackup = null,
        ICleanupLogger? logger = null,
        IEnumerable<string>? additionalBackupRoots = null,
        ProtectedStore? protectedStore = null,
        Func<string, bool>? isTrustedProtectedBackup = null)
    {
        // Yönetici izniyle silinenlerin yedekleri (%ProgramData%\Rootout\backup): yalnızca sahibi Administrators/SYSTEM
        // olan yedekler listelenir; geri yükleme ve silme yönetici izniyle yapılır.
        _protectedStore = protectedStore;
        _isTrustedProtectedBackup = isTrustedProtectedBackup ?? (path => protectedStore?.IsTrustedBackupFolder(path) == true);

        // Yalnızca okunur ek kökler (ör. eski ad: %LOCALAPPDATA%\cbaUninstaller\backup). Yeni yedekler hep ana köke yazılır.
        _additionalBackupRoots = (additionalBackupRoots ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .ToList();

        _backupRootDirectory = string.IsNullOrWhiteSpace(backupRootDirectory)
            ? AppInfo.BackupDirectory
            : backupRootDirectory;

        _guard = safetyGuard ?? new LeftoverSafetyGuard();
        _registryBackup = registryBackup ?? new WindowsRegistryBackupOperations(logger);
        _logger = logger ?? new FileCleanupLogger();
    }

    public string BackupRootDirectory => _backupRootDirectory;

    public IReadOnlyList<BackupEntry> ListBackups(CancellationToken cancellationToken = default)
    {
        var results = new List<BackupEntry>();
        foreach (var root in AllBackupRoots())
        {
            ListBackupsIn(root, results, cancellationToken, isProtected: false);
        }

        if (_protectedStore is not null &&
            !AllBackupRoots().Contains(_protectedStore.BackupDirectory, StringComparer.OrdinalIgnoreCase))
        {
            ListBackupsIn(_protectedStore.BackupDirectory, results, cancellationToken, isProtected: true);
        }

        return results.OrderByDescending(b => b.CreatedAtUtc).ToList();
    }

    private IEnumerable<string> AllBackupRoots()
        => new[] { _backupRootDirectory }.Concat(_additionalBackupRoots).Distinct(StringComparer.OrdinalIgnoreCase);

    private void ListBackupsIn(string backupRoot, List<BackupEntry> results, CancellationToken cancellationToken, bool isProtected)
    {
        if (!Directory.Exists(backupRoot))
        {
            return;
        }

        IEnumerable<string> subDirs;
        try
        {
            subDirs = Directory.EnumerateDirectories(backupRoot);
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Backup", "ListBackups", backupRoot, ex.GetType().Name);
            return;
        }

        foreach (var dirPath in subDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var di = new DirectoryInfo(dirPath);
                if (!di.Exists || (di.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                // Korumalı depoda sahibi güvenilir olmayan klasör (önceden bırakılmış sahte yedek) hiç gösterilmez.
                if (isProtected && !_isTrustedProtectedBackup(dirPath))
                {
                    _logger.LogSkipped("Backup", "ListProtected", dirPath, "UntrustedOwner");
                    continue;
                }

                var manifestPath = Path.Combine(dirPath, ManifestFileName);
                if (!File.Exists(manifestPath))
                {
                    results.Add(new BackupEntry(
                        dirPath,
                        di.Name,
                        di.Name,
                        di.LastWriteTimeUtc,
                        0,
                        MeasureDirectoryBytes(dirPath, cancellationToken),
                        IsCorrupt: true,
                        IsProtected: isProtected));
                    continue;
                }

                BackupManifest? manifest;
                try
                {
                    manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), JsonOptions);
                }
                catch (Exception ex)
                {
                    _logger.LogSkipped("Backup", "ParseManifest", manifestPath, ex.GetType().Name);
                    results.Add(new BackupEntry(
                        dirPath,
                        di.Name,
                        di.Name,
                        di.LastWriteTimeUtc,
                        0,
                        MeasureDirectoryBytes(dirPath, cancellationToken),
                        IsCorrupt: true,
                        IsProtected: isProtected));
                    continue;
                }

                if (manifest is null || string.IsNullOrWhiteSpace(manifest.ProgramName) || manifest.Items is null)
                {
                    results.Add(new BackupEntry(
                        dirPath,
                        di.Name,
                        di.Name,
                        di.LastWriteTimeUtc,
                        0,
                        MeasureDirectoryBytes(dirPath, cancellationToken),
                        IsCorrupt: true,
                        IsProtected: isProtected));
                    continue;
                }

                var actualBytes = MeasureDirectoryBytes(dirPath, cancellationToken);
                var reportedBytes = Math.Max(actualBytes, manifest.Items.Sum(i => i.SizeBytes));

                results.Add(new BackupEntry(
                    dirPath,
                    di.Name,
                    manifest.ProgramName,
                    manifest.CreatedAtUtc,
                    manifest.Items.Count,
                    reportedBytes,
                    IsCorrupt: false,
                    IsProtected: isProtected));
            }
            catch (Exception ex)
            {
                _logger.LogSkipped("Backup", "InspectBackup", dirPath, ex.GetType().Name);
            }
        }
    }

    public bool DeleteBackup(string backupFolderPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backupFolderPath))
        {
            return false;
        }

        // Yalnızca yedek kökü altındaki klasörler silinebilir (kökün kendisi, dış yollar ve junction yasak).
        if (!AllBackupRoots().Any(root => CleanupCategory.IsPathSafelyInsideRoot(backupFolderPath, root)))
        {
            _logger.LogSkipped("Backup", "DeleteBackupGuard", backupFolderPath, "OutsideBackupRootOrReparsePoint");
            return false;
        }

        try
        {
            if (!Directory.Exists(backupFolderPath))
            {
                return false;
            }

            var di = new DirectoryInfo(backupFolderPath);
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                _logger.LogSkipped("Backup", "DeleteBackupGuard", backupFolderPath, "ReparsePoint");
                return false;
            }

            DeleteDirectorySafe(backupFolderPath, cancellationToken);
            return !Directory.Exists(backupFolderPath);
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Backup", "DeleteBackup", backupFolderPath, ex.GetType().Name);
            return false;
        }
    }

    public LeftoverDeleteResult BackupAndDelete(
        string programName,
        IReadOnlyList<LeftoverCandidate> selectedCandidates,
        CancellationToken cancellationToken = default,
        IProgress<BackupProgress>? progress = null,
        BackupMode backupMode = BackupMode.Always)
    {
        if (selectedCandidates.Count == 0)
        {
            return new LeftoverDeleteResult(string.Empty, 0, 0, 0);
        }

        // Hangi öğelerin yedekleneceği önceden belirlenir; hiçbiri gerekmiyorsa yedek klasörü hiç açılmaz.
        var anyBackup = selectedCandidates.Any(c => BackupPolicy.ShouldBackup(c, backupMode));

        var safeProgramFolder = SanitizeFileName(programName);
        var backupFolderName = $"{DateTime.Now:yyyyMMdd_HHmmss}_{safeProgramFolder}";
        var backupFolderPath = Path.Combine(_backupRootDirectory, backupFolderName);
        var createdAtUtc = DateTime.UtcNow;
        var manifestItems = new List<BackupManifestItem>();

        if (anyBackup)
        {
            try
            {
                // Aynı saniyede ikinci bir yedek (aynı süreçte paralel veya iki ayrı uygulama örneği) önceki yedeğin
                // manifest'ini ezmesin: klasör sahipliği bir işaret dosyasının atomik olarak (CreateNew) oluşturulmasıyla alınır.
                backupFolderPath = ClaimNewBackupFolder(backupFolderName);
            }
            catch (Exception ex)
            {
                // Yedek klasörü oluşturulamazsa HİÇBİR öğe silinmez!
                _logger.LogSkipped("Backup", "CreateBackupRoot", backupFolderPath, ex.GetType().Name);
                return new LeftoverDeleteResult(string.Empty, 0, 0, selectedCandidates.Count);
            }

            // Manifest yazılabiliyor mu? Yazılamıyorsa hiçbir şey silinmez (yedek geri yüklenemez olurdu).
            if (!TryWriteManifest(backupFolderPath, programName, createdAtUtc, manifestItems))
            {
                TryDeleteFile(Path.Combine(backupFolderPath, OwnerMarkerFileName));
                TryDeleteDirectoryIfEmpty(backupFolderPath);
                return new LeftoverDeleteResult(string.Empty, 0, 0, selectedCandidates.Count);
            }
        }
        else
        {
            backupFolderPath = string.Empty;
        }

        int deletedWithoutBackupCount = 0;
        var skippedItems = new List<LeftoverCandidate>();

        long cleanedBytes = 0;
        int deletedCount = 0;
        int skippedCount = 0;

        // Alt klasörleri üst klasörden önce işle (yayıncı boş klasörü varsa en son işlensin)
        var orderedCandidates = selectedCandidates
            .OrderByDescending(c => c.FullPath.Length)
            .ToList();

        // Manifest her başarılı öğeden sonra yeniden yazılır: işlem yarıda kesilse bile o ana kadar
        // silinenler geri yüklenebilir. Manifest bir kez yazılamazsa kalan öğeler silinmez.
        var manifestBroken = false;
        var itemIndex = 0;
        var reporter = new DeleteProgressReporter(progress, orderedCandidates);
        foreach (var candidate in orderedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (itemIndex > 0)
            {
                reporter.EndItem();
            }

            itemIndex++;
            reporter.StartItem(itemIndex, candidate);

            if (!BackupPolicy.ShouldBackup(candidate, backupMode))
            {
                // Akıllı yedekleme / yedek kapalı: güvenlik denetçisi yine geçerli, sonra doğrudan silinir.
                if (TryDeleteWithoutBackup(candidate, cancellationToken, out var freedBytes))
                {
                    cleanedBytes += freedBytes;
                    deletedCount++;
                    deletedWithoutBackupCount++;
                }
                else
                {
                    skippedCount++;
                    skippedItems.Add(candidate);
                }

                continue;
            }

            if (manifestBroken)
            {
                skippedCount++;
                skippedItems.Add(candidate);
                continue;
            }

            if (candidate.Kind == LeftoverKind.RegistryKey)
            {
                if (!_guard.IsAllowedRegistryKey(candidate.FullPath))
                {
                    skippedCount++;
                    skippedItems.Add(candidate);
                    _logger.LogSkipped("Backup", "GuardRejectReg", candidate.FullPath, "BlacklistedOrOutsideRoot");
                    continue;
                }

                var relRegPath = Path.Combine("registry", $"{itemIndex:D3}_{SanitizeFileName(Path.GetFileName(candidate.FullPath))}.reg");
                var absRegPath = Path.Combine(backupFolderPath, relRegPath);

                // Önce yedekle; yedek başarısızsa ASLA silme!
                if (!_registryBackup.ExportKey(candidate.FullPath, absRegPath))
                {
                    skippedCount++;
                    skippedItems.Add(candidate);
                    _logger.LogSkipped("Backup", "RegExportFailed", candidate.FullPath, "BackupFailed");
                    continue;
                }

                if (!_registryBackup.DeleteKey(candidate.FullPath))
                {
                    skippedCount++;
                    skippedItems.Add(candidate);
                    _logger.LogSkipped("Backup", "RegDeleteFailed", candidate.FullPath, "DeleteFailed");
                    continue;
                }

                manifestItems.Add(new BackupManifestItem(candidate.FullPath, relRegPath, LeftoverKind.RegistryKey, 0, Location: candidate.Location));
                manifestBroken |= !TryWriteManifest(backupFolderPath, programName, createdAtUtc, manifestItems);
                deletedCount++;
            }
            else
            {
                if (!_guard.IsAllowedFileSystemPath(candidate.FullPath))
                {
                    skippedCount++;
                    skippedItems.Add(candidate);
                    _logger.LogSkipped("Backup", "GuardRejectPath", candidate.FullPath, "BlacklistedOrOutsideRoot");
                    continue;
                }

                var leaf = SanitizeFileName(Path.GetFileName(candidate.FullPath));
                var relBackupPath = Path.Combine("files", $"{itemIndex:D3}_{leaf}");
                var absBackupPath = Path.Combine(backupFolderPath, relBackupPath);

                if (candidate.Kind == LeftoverKind.File)
                {
                    if (TryBackupAndDeleteFile(candidate.FullPath, absBackupPath, out var fileBytes))
                    {
                        manifestItems.Add(new BackupManifestItem(candidate.FullPath, relBackupPath, LeftoverKind.File, fileBytes, Location: candidate.Location));
                        manifestBroken |= !TryWriteManifest(backupFolderPath, programName, createdAtUtc, manifestItems);
                        cleanedBytes += fileBytes;
                        deletedCount++;
                    }
                    else
                    {
                        skippedCount++;
                        skippedItems.Add(candidate);
                    }
                }
                else if (candidate.Kind == LeftoverKind.Folder)
                {
                    var outcome = TryBackupAndDeleteDirectory(candidate.FullPath, absBackupPath, out var dirBytes, cancellationToken, reporter.OnFileCopied);
                    if (outcome == DirectoryBackupOutcome.Completed)
                    {
                        manifestItems.Add(new BackupManifestItem(candidate.FullPath, relBackupPath, LeftoverKind.Folder, dirBytes, Location: candidate.Location));
                        manifestBroken |= !TryWriteManifest(backupFolderPath, programName, createdAtUtc, manifestItems);
                        cleanedBytes += dirBytes;
                        deletedCount++;
                    }
                    else if (outcome == DirectoryBackupOutcome.PartiallyDeleted)
                    {
                        // Yedek tam ama orijinalin bir kısmı silinemedi (kilitli dosya vb.).
                        // Silinen kısım geri yüklenebilsin diye manifest'e "kısmi" olarak yazılır.
                        manifestItems.Add(new BackupManifestItem(candidate.FullPath, relBackupPath, LeftoverKind.Folder, dirBytes, IsPartial: true, Location: candidate.Location));
                        manifestBroken |= !TryWriteManifest(backupFolderPath, programName, createdAtUtc, manifestItems);
                        skippedCount++;
                        skippedItems.Add(candidate);
                    }
                    else
                    {
                        skippedCount++;
                        skippedItems.Add(candidate);
                    }
                }
            }
        }

        reporter.Finish();

        if (manifestItems.Count == 0 && !string.IsNullOrEmpty(backupFolderPath))
        {
            TryDeleteFile(Path.Combine(backupFolderPath, ManifestFileName));
            TryDeleteFile(Path.Combine(backupFolderPath, OwnerMarkerFileName));
            TryDeleteDirectoryIfEmpty(backupFolderPath);
            backupFolderPath = string.Empty;
        }

        return new LeftoverDeleteResult(backupFolderPath, cleanedBytes, deletedCount, skippedCount, deletedWithoutBackupCount, skippedItems);
    }

    public BackupRestoreResult Restore(string backupFolderPath, CancellationToken cancellationToken = default)
    {
        var manifestPath = Path.Combine(backupFolderPath, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return new BackupRestoreResult(0, 0, 1);
        }

        BackupManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Restore", "ReadManifest", manifestPath, ex.GetType().Name);
            return new BackupRestoreResult(0, 0, 1);
        }

        if (manifest is null)
        {
            return new BackupRestoreResult(0, 0, 1);
        }

        int restored = 0;
        int conflicts = 0;
        int failed = 0;

        // Üst klasörleri alt klasörlerden önce geri yükle
        var orderedItems = manifest.Items.OrderBy(i => i.OriginalPath.Length).ToList();

        foreach (var item in orderedItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Manifest elle düzenlenmiş olabilir: yedek yolu yedek klasörünün dışına, hedef yol da
            // izinli köklerin dışına çıkamaz.
            var backupItemPath = Path.Combine(backupFolderPath, item.BackupRelativePath ?? string.Empty);
            if (string.IsNullOrWhiteSpace(item.BackupRelativePath) ||
                !CleanupCategory.IsPathSafelyInsideRoot(backupItemPath, backupFolderPath))
            {
                _logger.LogSkipped("Restore", "GuardBackupPath", backupItemPath, "OutsideBackupFolder");
                failed++;
                continue;
            }

            if (item.Kind == LeftoverKind.RegistryKey)
            {
                // Zorla kaldırmada silinen "Programlar" kaydı da (…\CurrentVersion\Uninstall\<anahtar>) geri yüklenebilir.
                if (!_guard.IsRestorableTarget(item.OriginalPath, LeftoverKind.RegistryKey))
                {
                    _logger.LogSkipped("Restore", "GuardRejectReg", item.OriginalPath, "BlacklistedOrOutsideRoot");
                    failed++;
                    continue;
                }

                if (_registryBackup.KeyExists(item.OriginalPath))
                {
                    conflicts++;
                    continue;
                }

                if (!RegFileOnlyTouchesKey(backupItemPath, item.OriginalPath))
                {
                    _logger.LogSkipped("Restore", "GuardRegFileContent", backupItemPath, "UnexpectedKeyInRegFile");
                    failed++;
                    continue;
                }

                if (_registryBackup.ImportKey(backupItemPath))
                {
                    restored++;
                }
                else
                {
                    failed++;
                }
            }
            else if (!_guard.IsRestorableTarget(item.OriginalPath, item.Kind, item.Location))
            {
                _logger.LogSkipped("Restore", "GuardRejectPath", item.OriginalPath, "BlacklistedOrOutsideRoot");
                failed++;
            }
            else if (item.Kind == LeftoverKind.File)
            {
                if (File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath))
                {
                    conflicts++;
                    continue;
                }

                try
                {
                    var parent = Path.GetDirectoryName(item.OriginalPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    MoveOrCopyFile(backupItemPath, item.OriginalPath);
                    restored++;
                }
                catch (Exception ex)
                {
                    _logger.LogSkipped("Restore", "File", item.OriginalPath, ex.GetType().Name);
                    failed++;
                }
            }
            else if (item.Kind == LeftoverKind.Folder)
            {
                if (item.IsPartial && Directory.Exists(item.OriginalPath))
                {
                    // Kısmi silmede orijinal klasör hâlâ duruyor: yalnızca eksik dosyaları geri koy, hiçbir şeyin üzerine yazma.
                    try
                    {
                        var copied = MergeMissingFiles(backupItemPath, item.OriginalPath, cancellationToken);
                        if (copied > 0)
                        {
                            restored++;
                        }
                        else
                        {
                            conflicts++;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogSkipped("Restore", "FolderMerge", item.OriginalPath, ex.GetType().Name);
                        failed++;
                    }

                    continue;
                }

                if (Directory.Exists(item.OriginalPath) || File.Exists(item.OriginalPath))
                {
                    conflicts++;
                    continue;
                }

                try
                {
                    var parent = Path.GetDirectoryName(item.OriginalPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    MoveOrCopyDirectory(backupItemPath, item.OriginalPath, cancellationToken);
                    restored++;
                }
                catch (Exception ex)
                {
                    _logger.LogSkipped("Restore", "Folder", item.OriginalPath, ex.GetType().Name);
                    failed++;
                }
            }
        }

        return new BackupRestoreResult(restored, conflicts, failed);
    }

    /// <summary>Yedek almadan siler. Denetçinin izin vermediği hiçbir şeye dokunulmaz.</summary>
    private bool TryDeleteWithoutBackup(LeftoverCandidate candidate, CancellationToken cancellationToken, out long bytes)
    {
        bytes = 0;
        try
        {
            switch (candidate.Kind)
            {
                case LeftoverKind.RegistryKey:
                    if (!_guard.IsAllowedRegistryKey(candidate.FullPath))
                    {
                        _logger.LogSkipped("Delete", "GuardRejectReg", candidate.FullPath, "BlacklistedOrOutsideRoot");
                        return false;
                    }

                    return _registryBackup.DeleteKey(candidate.FullPath);

                case LeftoverKind.File:
                {
                    if (!_guard.IsAllowedFileSystemPath(candidate.FullPath))
                    {
                        _logger.LogSkipped("Delete", "GuardRejectPath", candidate.FullPath, "BlacklistedOrOutsideRoot");
                        return false;
                    }

                    var fi = new FileInfo(candidate.FullPath);
                    if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }

                    bytes = fi.Length;
                    if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
                    {
                        fi.Attributes &= ~FileAttributes.ReadOnly;
                    }

                    File.Delete(candidate.FullPath);
                    return true;
                }

                default:
                {
                    if (!_guard.IsAllowedFileSystemPath(candidate.FullPath))
                    {
                        _logger.LogSkipped("Delete", "GuardRejectPath", candidate.FullPath, "BlacklistedOrOutsideRoot");
                        return false;
                    }

                    var di = new DirectoryInfo(candidate.FullPath);
                    if (!di.Exists || (di.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }

                    bytes = MeasureDirectoryBytes(candidate.FullPath, cancellationToken);
                    DeleteDirectorySafe(candidate.FullPath, cancellationToken);
                    return true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Delete", "NoBackupDelete", candidate.FullPath, ex.GetType().Name);
            return false;
        }
    }

    private const string OwnerMarkerFileName = ".rootout-backup";

    private string ClaimNewBackupFolder(string baseName)
    {
        Directory.CreateDirectory(_backupRootDirectory);
        if (LeftoverSafetyGuard.HasReparsePointInChain(_backupRootDirectory))
        {
            throw new IOException("Backup root is a reparse point");
        }

        for (var attempt = 1; attempt <= 1000; attempt++)
        {
            var candidate = Path.Combine(_backupRootDirectory, attempt == 1 ? baseName : $"{baseName}_{attempt}");
            if (Directory.Exists(candidate) || File.Exists(candidate))
            {
                continue;
            }

            Directory.CreateDirectory(candidate);
            try
            {
                using (new FileStream(Path.Combine(candidate, OwnerMarkerFileName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                }

                return candidate;
            }
            catch (IOException)
            {
                // Başka bir işlem aynı klasörü aynı anda aldı: sıradaki adı dene.
            }
        }

        throw new IOException("No free backup folder name");
    }

    private bool TryBackupAndDeleteFile(string sourcePath, string backupDestPath, out long bytes)
    {
        bytes = 0;
        if (!File.Exists(sourcePath))
        {
            return false;
        }

        try
        {
            var fi = new FileInfo(sourcePath);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            bytes = fi.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(backupDestPath)!);

            if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
            {
                fi.Attributes &= ~FileAttributes.ReadOnly;
            }

            MoveOrCopyFile(sourcePath, backupDestPath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Backup", "File", sourcePath, ex.GetType().Name);
            return false;
        }
    }

    private enum DirectoryBackupOutcome
    {
        Failed,
        Completed,
        PartiallyDeleted
    }

    private DirectoryBackupOutcome TryBackupAndDeleteDirectory(
        string sourceDir,
        string backupDestDir,
        out long totalBytes,
        CancellationToken cancellationToken,
        Action<string, long, long>? onFileCopied = null)
    {
        totalBytes = 0;
        if (!Directory.Exists(sourceDir))
        {
            return DirectoryBackupOutcome.Failed;
        }

        try
        {
            var dirInfo = new DirectoryInfo(sourceDir);
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return DirectoryBackupOutcome.Failed;
            }

            totalBytes = MeasureDirectoryBytes(sourceDir, cancellationToken);
            Directory.CreateDirectory(Path.GetDirectoryName(backupDestDir)!);

            // Aynı sürücüdeyse atomik taşıma dene; farklı sürücü veya kilitli dosya varsa güvenli kopyala+sil.
            if (IsSameVolume(sourceDir, backupDestDir) && !ContainsReparsePoint(sourceDir))
            {
                try
                {
                    Directory.Move(sourceDir, backupDestDir);
                    return DirectoryBackupOutcome.Completed;
                }
                catch
                {
                    // Kopyala + sil fallback
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Backup", "Folder", sourceDir, ex.GetType().Name);
            return DirectoryBackupOutcome.Failed;
        }

        // 1) Tam kopya. Okunamayan tek bir dosya bile varsa yarım kopya silinir ve orijinale DOKUNULMAZ.
        try
        {
            var measuredBytes = totalBytes;
            CopyDirectorySafe(
                sourceDir,
                backupDestDir,
                cancellationToken,
                StrictCopyOptions,
                onFileCopied is null ? null : (path, length) => onFileCopied(path, length, measuredBytes));
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Backup", "FolderCopy", sourceDir, ex.GetType().Name);
            TryDeleteDirectoryTree(backupDestDir);
            return DirectoryBackupOutcome.Failed;
        }

        // 2) Kopya tamamlandıktan sonra orijinali sil. Yarıda kalırsa yedek yine de tam ve geri yüklenebilir.
        try
        {
            DeleteDirectorySafe(sourceDir, cancellationToken);
            return DirectoryBackupOutcome.Completed;
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Backup", "FolderDeletePartial", sourceDir, ex.GetType().Name);
            return Directory.Exists(sourceDir)
                ? DirectoryBackupOutcome.PartiallyDeleted
                : DirectoryBackupOutcome.Completed;
        }
    }

    private static void MoveOrCopyFile(string source, string destination)
    {
        if (IsSameVolume(source, destination))
        {
            File.Move(source, destination);
        }
        else
        {
            File.Copy(source, destination, overwrite: false);
            File.Delete(source);
        }
    }

    private static void MoveOrCopyDirectory(string source, string destination, CancellationToken cancellationToken)
    {
        if (IsSameVolume(source, destination))
        {
            Directory.Move(source, destination);
        }
        else
        {
            CopyDirectorySafe(source, destination, cancellationToken);
            DeleteDirectorySafe(source, cancellationToken);
        }
    }

    private static void CopyDirectorySafe(
        string sourceDir,
        string destDir,
        CancellationToken cancellationToken,
        EnumerationOptions? options = null,
        Action<string, long>? onFileCopied = null)
    {
        options ??= SafeCopyOptions;
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fi = new FileInfo(file);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            var targetFile = Path.Combine(destDir, fi.Name);
            File.Copy(file, targetFile, overwrite: false);
            onFileCopied?.Invoke(file, fi.Length);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var di = new DirectoryInfo(subDir);
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            CopyDirectorySafe(subDir, Path.Combine(destDir, di.Name), cancellationToken, options, onFileCopied);
        }
    }

    private static void DeleteDirectorySafe(string dirPath, CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(dirPath, "*", SafeCopyOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fi = new FileInfo(file);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
            {
                fi.Attributes &= ~FileAttributes.ReadOnly;
            }

            File.Delete(file);
        }

        foreach (var subDir in Directory.EnumerateDirectories(dirPath, "*", SafeCopyOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var di = new DirectoryInfo(subDir);
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            DeleteDirectorySafe(subDir, cancellationToken);
        }

        Directory.Delete(dirPath, recursive: false);
    }

    private static long MeasureDirectoryBytes(string dirPath, CancellationToken cancellationToken)
    {
        long total = 0;
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        try
        {
            foreach (var file in Directory.EnumerateFiles(dirPath, "*", opts))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var fi = new FileInfo(file);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        total += fi.Length;
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return total;
    }

    private static bool ContainsReparsePoint(string dirPath)
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dirPath, "*", SearchOption.AllDirectories))
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
        }
        catch
        {
            return true;
        }

        return false;
    }

    private static bool IsSameVolume(string pathA, string pathB)
    {
        var rootA = Path.GetPathRoot(Path.GetFullPath(pathA));
        var rootB = Path.GetPathRoot(Path.GetFullPath(pathB));
        return string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteDirectoryIfEmpty(string dirPath)
    {
        try
        {
            if (Directory.Exists(dirPath) && !Directory.EnumerateFileSystemEntries(dirPath).Any())
            {
                Directory.Delete(dirPath);
            }
        }
        catch
        {
        }
    }

    private bool TryWriteManifest(
        string backupFolderPath,
        string programName,
        DateTime createdAtUtc,
        IReadOnlyList<BackupManifestItem> items)
    {
        var manifestPath = Path.Combine(backupFolderPath, ManifestFileName);
        var tempPath = manifestPath + ".tmp";
        try
        {
            var manifest = new BackupManifest(programName, createdAtUtc, items.ToList());
            File.WriteAllText(tempPath, JsonSerializer.Serialize(manifest, JsonOptions));
            File.Move(tempPath, manifestPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Backup", "WriteManifest", manifestPath, ex.GetType().Name);
            TryDeleteFile(tempPath);
            return false;
        }
    }

    private static int MergeMissingFiles(string sourceDir, string destDir, CancellationToken cancellationToken)
    {
        var copied = 0;
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SafeCopyOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destDir, Path.GetFileName(file));
            if (File.Exists(target) || Directory.Exists(target))
            {
                continue;
            }

            File.Copy(file, target, overwrite: false);
            copied++;
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir, "*", SafeCopyOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destDir, Path.GetFileName(subDir));
            if (File.Exists(target))
            {
                continue;
            }

            if (Directory.Exists(target) && (new DirectoryInfo(target).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            copied += MergeMissingFiles(subDir, target, cancellationToken);
        }

        return copied;
    }

    /// <summary>
    /// reg.exe ile içe aktarılacak dosyadaki her [anahtar] satırı, beklenen HKCU anahtarının kendisi
    /// veya altı olmalı. Başka bir anahtara yazan/silen satır varsa içe aktarma yapılmaz.
    /// </summary>
    /// <summary>
    /// Yedekle+sil ilerlemesi: her öğe boyutuyla ağırlıklandırılır (bilinmeyen boyutlu öğeler de pay alır),
    /// klasörlerde kopyalanan her dosyayla ilerler. UI'ı boğmamak için bildirimler ~80 ms'de bir yapılır.
    /// </summary>
    private sealed class DeleteProgressReporter
    {
        private const long MinimumItemWeight = 256 * 1024;
        private const long ThrottleMilliseconds = 80;

        private readonly IProgress<BackupProgress>? _progress;
        private readonly int _count;
        private readonly double _total;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private double _completed;
        private double _itemWeight;
        private long _itemCopiedBytes;
        private int _index;
        private string _currentPath = string.Empty;
        private long _lastReportMs = -ThrottleMilliseconds;

        public DeleteProgressReporter(IProgress<BackupProgress>? progress, IReadOnlyList<LeftoverCandidate> items)
        {
            _progress = progress;
            _count = items.Count;
            _total = Math.Max(1, items.Sum(Weight));
        }

        private static double Weight(LeftoverCandidate c) => Math.Max(c.SizeBytes, MinimumItemWeight);

        public void StartItem(int index, LeftoverCandidate candidate)
        {
            _index = index;
            _itemWeight = Weight(candidate);
            _itemCopiedBytes = 0;
            _currentPath = candidate.FullPath;
            Report(_completed, force: true);
        }

        public void OnFileCopied(string path, long length, long itemTotalBytes)
        {
            _itemCopiedBytes += length;
            _currentPath = path;
            // Kopyalama öğe payının %90'ı; kalan %10 orijinalin silinmesi.
            var fraction = itemTotalBytes > 0 ? Math.Min(1.0, _itemCopiedBytes / (double)itemTotalBytes) : 0;
            Report(_completed + (_itemWeight * fraction * 0.9), force: false);
        }

        public void EndItem()
        {
            _completed += _itemWeight;
        }

        public void Finish()
        {
            if (_index > 0)
            {
                EndItem();
            }

            Report(_total, force: true);
        }

        private void Report(double weightDone, bool force)
        {
            if (_progress is null)
            {
                return;
            }

            var now = _clock.ElapsedMilliseconds;
            if (!force && now - _lastReportMs < ThrottleMilliseconds)
            {
                return;
            }

            _lastReportMs = now;
            _progress.Report(new BackupProgress(Math.Clamp(weightDone / _total, 0, 1), _currentPath, _index, _count));
        }
    }

    public static bool RegFileOnlyTouchesKey(string regFilePath, string expectedKeyPath)
    {
        // HKCU (kalıntılar) ve HKLM (zorla kaldırmada silinen Programlar kaydı) desteklenir.
        string expectedLong;
        if (expectedKeyPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase))
        {
            expectedLong = @"HKEY_CURRENT_USER\" + expectedKeyPath[5..].TrimEnd('\\');
        }
        else if (expectedKeyPath.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase))
        {
            expectedLong = @"HKEY_LOCAL_MACHINE\" + expectedKeyPath[5..].TrimEnd('\\');
        }
        else
        {
            return false;
        }

        try
        {
            // reg export UTF-16 (BOM'lu) yazar; StreamReader BOM'dan kodlamayı algılar.
            using var reader = new StreamReader(regFilePath, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith('['))
                {
                    continue;
                }

                var key = trimmed.TrimStart('[').TrimEnd(']').TrimStart('-').Trim();
                var isSameOrChild =
                    string.Equals(key, expectedLong, StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith(expectedLong + "\\", StringComparison.OrdinalIgnoreCase);
                if (!isSameOrChild)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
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

    private static void TryDeleteDirectoryTree(string dirPath)
    {
        try
        {
            if (Directory.Exists(dirPath))
            {
                var di = new DirectoryInfo(dirPath);
                if ((di.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    DeleteDirectorySafe(dirPath, CancellationToken.None);
                }
            }
        }
        catch
        {
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "item" : cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }
}

/// <summary>Yedekle+sil ilerlemesi: oran (0-1), şu an işlenen dosya/klasör/kayıt yolu ve öğe sırası.</summary>
public sealed record BackupProgress(double Fraction, string CurrentPath, int ItemIndex, int ItemCount);
