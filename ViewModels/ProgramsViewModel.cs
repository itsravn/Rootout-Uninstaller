using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;
using Rootout.Core.Programs;
using Rootout.Core.Uninstall;

namespace Rootout.ViewModels;

public sealed class ProgramsViewModel : INotifyPropertyChanged
{
    private static readonly ProgramListService Service = new();
    private static UninstallerRunner Uninstaller => UninstallServices.Uninstaller;
    private static BatchUninstallService Batch => UninstallServices.Batch;
    private static ForcedUninstallService Forced => UninstallServices.Forced;
    // Tarayıcı ve yedekleme AYNI güvenlik denetçisini paylaşır (kurulum klasörü gibi tek tek izin verilen yollar için).
    private static LeftoverScanner Scanner => UninstallServices.Scanner;
    private static BackupService Backups => UninstallServices.Backups;

    private static IReadOnlyList<InstalledProgram>? _cachedPrograms;

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _scanCts;
    private IReadOnlyList<InstalledProgram> _allPrograms = [];
    private string _searchQuery = string.Empty;
    private ProgramSortColumn _sortColumn = ProgramSortColumn.Name;
    private bool _sortAscending = true;
    private bool _isLoading;
    private bool _isUninstalling;
    private ProgramItemViewModel? _selectedProgram;
    private int _selectedDriveIndex;
    private bool _hideWindowsComponents;
    private bool _hideRuntimesAndDrivers;
    private bool _onlyStale;
    private IReadOnlyList<DriveDescriptor> _fixedDrives = [];
    private int _selectedSortOptionIndex;
    private string _statusBannerText = string.Empty;

    private bool _isLeftoverPanelOpen;
    private bool _isScanningLeftovers;
    private bool _isDeletingLeftovers;
    private string _leftoverProgramName = string.Empty;
    private string _leftoverResultMessage = string.Empty;

    // ---- Toplu kaldırma ----
    private readonly HashSet<string> _checkedKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _preferSilent = true;
    private bool _isBatchRunning;
    private bool _batchStopRequested;
    private CancellationTokenSource? _batchCts;
    private int _batchPercent;
    private string _batchCurrentText = string.Empty;

    // ---- Kalıntı paneli modu (tek program / toplu / zorla) ----
    private LeftoverPanelMode _leftoverMode = LeftoverPanelMode.Single;
    private string _leftoverBackupName = string.Empty;
    private int _batchProgramCount;

    // ---- İsteğe bağlı yönetici izni ----
    private IReadOnlyList<LeftoverCandidate> _pendingElevation = [];
    private bool _isElevating;
    private bool _selectedUninstallerMissing;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ProgramItemViewModel> FilteredPrograms { get; } = [];
    public ObservableCollection<LeftoverItemViewModel> LeftoverCandidates { get; } = [];

    public string TitleText => LocalizationService.Get("Programs.Title");
    public string SearchPlaceholderText => LocalizationService.Get("Programs.SearchPlaceholder");
    public string RefreshText => LocalizationService.Get("Programs.Refresh");
    public string LoadingText => LocalizationService.Get("Programs.Loading");
    public string DetailPublisherLabel => LocalizationService.Get("Programs.DetailPublisher");
    public string DetailSizeLabel => LocalizationService.Get("Programs.DetailSize");
    public string DetailInstallDateLabel => LocalizationService.Get("Programs.DetailInstallDate");
    public string DetailLastUsedLabel => LocalizationService.Get("Programs.DetailLastUsed");
    public string DetailSourceLabel => LocalizationService.Get("Programs.DetailSource");
    public string DetailVersionLabel => LocalizationService.Get("Programs.DetailVersion");
    public string DetailInstallLocationLabel => LocalizationService.Get("Programs.DetailInstallLocation");
    public string UninstallButtonText => LocalizationService.Get("Programs.UninstallButton");
    public string UninstallingText => LocalizationService.Get("Programs.Uninstalling");
    public string LeftoversSubtitleText => LocalizationService.Get("Leftovers.Subtitle");
    public string LeftoversScanningText => LocalizationService.Get("Leftovers.Scanning");
    public string LeftoversDeletingText => LocalizationService.Get("Leftovers.Deleting");

    /// <summary>Yedekle+sil ilerlemesi (yüzde ve işlenen öğe).</summary>
    public DeleteProgressViewModel DeleteProgress { get; } = new();
    public string LeftoversEmptyText => LocalizationService.Get("Leftovers.Empty");
    public string LeftoversSkipText => LocalizationService.Get("Leftovers.Skip");
    public string LeftoversDeleteSelectedText => LocalizationService.Get("Leftovers.DeleteSelected");

    // ---- Filtreler (disk, Windows bileşenleri, çalışma zamanları/sürücüler, uzun süredir kullanılmayanlar) ----

    /// <summary>"Tüm diskler" + her sabit disk için bir seçenek. İlk öğe her zaman "Tüm diskler".</summary>
    public ObservableCollection<DriveFilterOption> DriveOptions { get; } = [];

    public int SelectedDriveIndex
    {
        get => _selectedDriveIndex;
        set
        {
            if (_selectedDriveIndex != value && value >= 0 && value < Math.Max(1, DriveOptions.Count))
            {
                _selectedDriveIndex = value;
                OnPropertyChanged();
                ApplyFilterAndSort();
            }
        }
    }

    public bool HideWindowsComponents
    {
        get => _hideWindowsComponents;
        set => SetFilterFlag(ref _hideWindowsComponents, value);
    }

    public bool HideRuntimesAndDrivers
    {
        get => _hideRuntimesAndDrivers;
        set => SetFilterFlag(ref _hideRuntimesAndDrivers, value);
    }

    public bool OnlyStale
    {
        get => _onlyStale;
        set => SetFilterFlag(ref _onlyStale, value);
    }

    public string FiltersButtonText
    {
        get
        {
            var active = (HideWindowsComponents ? 1 : 0) + (HideRuntimesAndDrivers ? 1 : 0) + (OnlyStale ? 1 : 0);
            var label = LocalizationService.Get("Programs.Filters");
            return active > 0 ? $"{label} ({active})" : label;
        }
    }

    public string FilterHideWindowsText => LocalizationService.Get("Programs.FilterHideWindows");
    public string FilterHideRuntimesText => LocalizationService.Get("Programs.FilterHideRuntimes");
    public string FilterOnlyStaleText => LocalizationService.Format("Programs.FilterOnlyStale", ProgramFilters.DefaultStaleDays);
    public string FilterResetText => LocalizationService.Get("Programs.FilterReset");

    // ---- Özet kartları (tüm yüklü programlar üzerinden) ----
    public string StatInstalledLabel => LocalizationService.Get("Programs.StatInstalled");
    public string StatTotalSizeLabel => LocalizationService.Get("Programs.StatTotalSize");
    public string StatStaleLabel => LocalizationService.Format("Programs.StatStale", ProgramFilters.DefaultStaleDays);
    public string StatInstalledValue => _allPrograms.Count.ToString(LocalizationService.GetCulture());
    public string StatTotalSizeValue
    {
        get
        {
            var total = _allPrograms.Sum(p => p.EstimatedSizeBytes ?? 0);
            return total > 0 ? ByteSizeFormatter.Format(total) : "—";
        }
    }
    public string StatStaleValue
    {
        get
        {
            var now = DateTime.UtcNow;
            return _allPrograms.Count(p => ProgramFilters.IsStale(p, now)).ToString(LocalizationService.GetCulture());
        }
    }

    public void ResetFilters()
    {
        _hideWindowsComponents = false;
        _hideRuntimesAndDrivers = false;
        _onlyStale = false;
        _selectedDriveIndex = 0;
        OnPropertyChanged(nameof(HideWindowsComponents));
        OnPropertyChanged(nameof(HideRuntimesAndDrivers));
        OnPropertyChanged(nameof(OnlyStale));
        OnPropertyChanged(nameof(SelectedDriveIndex));
        OnPropertyChanged(nameof(FiltersButtonText));
        ApplyFilterAndSort();
    }

    private void SetFilterFlag(ref bool field, bool value, [CallerMemberName] string? propertyName = null)
    {
        if (field == value)
        {
            return;
        }

        field = value;
        OnPropertyChanged(propertyName);
        OnPropertyChanged(nameof(FiltersButtonText));
        ApplyFilterAndSort();
    }

    private void RebuildDriveOptions()
    {
        var previousRoot = _selectedDriveIndex > 0 && _selectedDriveIndex < DriveOptions.Count
            ? DriveOptions[_selectedDriveIndex].Root
            : null;

        if (_fixedDrives.Count == 0)
        {
            _fixedDrives = ProgramFilters.GetFixedDrives();
        }

        var countsByRoot = _allPrograms
            .Select(ProgramFilters.GetDriveRoot)
            .Where(r => r is not null)
            .GroupBy(r => r!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        // Disk listesinde olmayan ama programların bulunduğu kökler de (ör. çıkarılmış disk) gösterilir.
        var roots = _fixedDrives.Select(d => d.Root)
            .Concat(countsByRoot.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();

        DriveOptions.Clear();
        DriveOptions.Add(new DriveFilterOption(null, LocalizationService.Get("Programs.AllDrives"), _allPrograms.Count));
        foreach (var root in roots)
        {
            var label = _fixedDrives.FirstOrDefault(d => string.Equals(d.Root, root, StringComparison.OrdinalIgnoreCase))?.Label;
            if (string.IsNullOrWhiteSpace(label))
            {
                label = LocalizationService.Get("Programs.LocalDisk");
            }

            DriveOptions.Add(new DriveFilterOption(root, $"{root.TrimEnd('\\')} {label}", countsByRoot.GetValueOrDefault(root)));
        }

        var restored = previousRoot is null
            ? 0
            : DriveOptions.ToList().FindIndex(o => string.Equals(o.Root, previousRoot, StringComparison.OrdinalIgnoreCase));
        _selectedDriveIndex = Math.Max(0, restored);
        OnPropertyChanged(nameof(DriveOptions));
        OnPropertyChanged(nameof(SelectedDriveIndex));
    }

    private IEnumerable<InstalledProgram> ApplyCategoryFilters(IEnumerable<InstalledProgram> programs)
    {
        var root = _selectedDriveIndex > 0 && _selectedDriveIndex < DriveOptions.Count
            ? DriveOptions[_selectedDriveIndex].Root
            : null;
        var now = DateTime.UtcNow;

        return programs.Where(p =>
            (root is null || string.Equals(ProgramFilters.GetDriveRoot(p), root, StringComparison.OrdinalIgnoreCase)) &&
            (!HideWindowsComponents || !ProgramFilters.IsWindowsComponent(p)) &&
            (!HideRuntimesAndDrivers || !ProgramFilters.IsRuntimeOrDriver(p)) &&
            (!OnlyStale || ProgramFilters.IsStale(p, now)));
    }

    public IReadOnlyList<string> SortOptions { get; } =
    [
        LocalizationService.Get("Programs.SortName"),
        LocalizationService.Get("Programs.SortSize"),
        LocalizationService.Get("Programs.SortInstallDate"),
        LocalizationService.Get("Programs.SortLastUsed")
    ];

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (_searchQuery != value)
            {
                _searchQuery = value;
                OnPropertyChanged();
                ApplyFilterAndSort();
            }
        }
    }

    public int SelectedSortOptionIndex
    {
        get => _selectedSortOptionIndex;
        set
        {
            if (_selectedSortOptionIndex != value && value >= 0 && value < SortOptions.Count)
            {
                _selectedSortOptionIndex = value;
                OnPropertyChanged();

                (_sortColumn, _sortAscending) = value switch
                {
                    0 => (ProgramSortColumn.Name, true),
                    1 => (ProgramSortColumn.Size, false),
                    2 => (ProgramSortColumn.InstallDate, false),
                    3 => (ProgramSortColumn.LastUsed, false),
                    _ => (ProgramSortColumn.Name, true)
                };

                NotifySortHeadersChanged();
                ApplyFilterAndSort();
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (_isLoading != value)
            {
                _isLoading = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LoadingVisibility));
                OnPropertyChanged(nameof(ContentVisibility));
                OnPropertyChanged(nameof(CanRefresh));
                OnPropertyChanged(nameof(CanUninstall));
                OnPropertyChanged(nameof(CanForceUninstall));
                OnPropertyChanged(nameof(CanBatchUninstall));
            }
        }
    }

    public bool IsUninstalling
    {
        get => _isUninstalling;
        private set
        {
            if (_isUninstalling != value)
            {
                _isUninstalling = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanUninstall));
                OnPropertyChanged(nameof(CanForceUninstall));
                OnPropertyChanged(nameof(CanBatchUninstall));
                OnPropertyChanged(nameof(UninstallProgressVisibility));
            }
        }
    }

    public bool CanRefresh => !IsLoading && !IsUninstalling && !IsBatchRunning;
    public bool CanUninstall => SelectedProgram is not null && !IsLoading && !IsUninstalling && !IsBatchRunning && !IsLeftoverPanelOpen;
    public Visibility LoadingVisibility => IsLoading ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ContentVisibility => !IsLoading ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UninstallProgressVisibility => IsUninstalling ? Visibility.Visible : Visibility.Collapsed;

    public string StatusBannerText
    {
        get => _statusBannerText;
        private set
        {
            if (_statusBannerText != value)
            {
                _statusBannerText = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusBannerVisibility));
            }
        }
    }

    public Visibility StatusBannerVisibility => !string.IsNullOrWhiteSpace(StatusBannerText)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public ProgramItemViewModel? SelectedProgram
    {
        get => _selectedProgram;
        set
        {
            if (_selectedProgram != value)
            {
                if (_selectedProgram is not null)
                {
                    _selectedProgram.IsSelected = false;
                }

                _selectedProgram = value;

                if (_selectedProgram is not null)
                {
                    _selectedProgram.IsSelected = true;
                }

                SelectedUninstallerMissing = _selectedProgram is not null && ForcedUninstallService.IsUninstallerMissing(_selectedProgram.Model);

                OnPropertyChanged();
                OnPropertyChanged(nameof(DetailPanelVisibility));
                OnPropertyChanged(nameof(CanUninstall));
                OnPropertyChanged(nameof(CanForceUninstall));
                OnPropertyChanged(nameof(CanBatchUninstall));
            }
        }
    }

    public Visibility DetailPanelVisibility => SelectedProgram is not null ? Visibility.Visible : Visibility.Collapsed;

    public string CountSummary => LocalizationService.Format("Programs.CountFormat", FilteredPrograms.Count);
    public string NameHeaderText => BuildHeaderText(LocalizationService.Get("Programs.ColName"), ProgramSortColumn.Name);
    public string SizeHeaderText => BuildHeaderText(LocalizationService.Get("Programs.ColSize"), ProgramSortColumn.Size);
    public string InstallDateHeaderText => BuildHeaderText(LocalizationService.Get("Programs.ColInstallDate"), ProgramSortColumn.InstallDate);
    public string LastUsedHeaderText => BuildHeaderText(LocalizationService.Get("Programs.ColLastUsed"), ProgramSortColumn.LastUsed);

    public bool IsLeftoverPanelOpen
    {
        get => _isLeftoverPanelOpen;
        private set
        {
            if (_isLeftoverPanelOpen != value)
            {
                _isLeftoverPanelOpen = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LeftoverPanelVisibility));
                OnPropertyChanged(nameof(CanUninstall));
                OnPropertyChanged(nameof(CanForceUninstall));
                OnPropertyChanged(nameof(CanBatchUninstall));
            }
        }
    }

    public bool IsScanningLeftovers
    {
        get => _isScanningLeftovers;
        private set
        {
            if (_isScanningLeftovers != value)
            {
                _isScanningLeftovers = value;
                OnPropertyChanged();
                NotifyLeftoverUiChanged();
            }
        }
    }

    public bool IsDeletingLeftovers
    {
        get => _isDeletingLeftovers;
        private set
        {
            if (_isDeletingLeftovers != value)
            {
                _isDeletingLeftovers = value;
                OnPropertyChanged();
                NotifyLeftoverUiChanged();
            }
        }
    }

    public string LeftoverPanelTitle => _leftoverMode switch
    {
        LeftoverPanelMode.Batch => LocalizationService.Format("Batch.LeftoverTitleFormat", _batchProgramCount),
        LeftoverPanelMode.Forced => LocalizationService.Format("Forced.LeftoverTitleFormat", _leftoverProgramName),
        _ => LocalizationService.Format("Leftovers.TitleFormat", _leftoverProgramName)
    };

    public string LeftoverPanelSubtitle => _leftoverMode == LeftoverPanelMode.Forced
        ? LocalizationService.Get("Forced.Subtitle")
        : LocalizationService.Get("Leftovers.Subtitle");

    public bool IsForcedMode => _leftoverMode == LeftoverPanelMode.Forced;

    public Visibility ForcedWarningVisibility => IsForcedMode ? Visibility.Visible : Visibility.Collapsed;

    public string LeftoverResultMessage
    {
        get => _leftoverResultMessage;
        private set
        {
            if (_leftoverResultMessage != value)
            {
                _leftoverResultMessage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LeftoverResultVisibility));
            }
        }
    }

    public Visibility LeftoverPanelVisibility => IsLeftoverPanelOpen ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LeftoverScanningVisibility => IsScanningLeftovers ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LeftoverDeletingVisibility => IsDeletingLeftovers ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LeftoverEmptyVisibility => !IsScanningLeftovers && !IsDeletingLeftovers && LeftoverCandidates.Count == 0 && string.IsNullOrEmpty(LeftoverResultMessage)
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility LeftoverListVisibility => !IsScanningLeftovers && LeftoverCandidates.Count > 0
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility LeftoverResultVisibility => !string.IsNullOrWhiteSpace(LeftoverResultMessage)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public bool CanDeleteSelectedLeftovers =>
        !IsScanningLeftovers && !IsDeletingLeftovers && !IsElevating && LeftoverCandidates.Any(c => c.IsChecked);

    // ---------------- Toplu kaldırma ----------------

    public int CheckedCount => _checkedKeys.Count;

    public Visibility BatchBarVisibility => CheckedCount > 0 || IsBatchRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BatchIdleVisibility => !IsBatchRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BatchRunningVisibility => IsBatchRunning ? Visibility.Visible : Visibility.Collapsed;

    public string BatchSelectedSummary
    {
        get
        {
            var total = GetCheckedPrograms().Sum(p => p.EstimatedSizeBytes ?? 0);
            return total > 0
                ? LocalizationService.Format("Batch.SelectedSummaryWithSize", CheckedCount, ByteSizeFormatter.Format(total))
                : LocalizationService.Format("Batch.SelectedSummary", CheckedCount);
        }
    }

    public string BatchSilentText => LocalizationService.Get("Batch.SilentToggle");
    public string BatchSilentTooltip => LocalizationService.Get("Batch.SilentTooltip");
    public string BatchUninstallText => LocalizationService.Get("Batch.UninstallSelected");
    public string BatchSelectVisibleText => LocalizationService.Get("Batch.SelectVisible");
    public string BatchClearText => LocalizationService.Get("Batch.ClearSelection");
    public string BatchStopText => LocalizationService.Get("Batch.Stop");

    public bool PreferSilent
    {
        get => _preferSilent;
        set
        {
            if (_preferSilent != value)
            {
                _preferSilent = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsBatchRunning
    {
        get => _isBatchRunning;
        private set
        {
            if (_isBatchRunning != value)
            {
                _isBatchRunning = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BatchBarVisibility));
                OnPropertyChanged(nameof(BatchIdleVisibility));
                OnPropertyChanged(nameof(BatchRunningVisibility));
                OnPropertyChanged(nameof(CanBatchUninstall));
                OnPropertyChanged(nameof(CanUninstall));
                OnPropertyChanged(nameof(CanForceUninstall));
                OnPropertyChanged(nameof(CanBatchUninstall));
                OnPropertyChanged(nameof(CanForceUninstall));
                OnPropertyChanged(nameof(CanRefresh));
                OnPropertyChanged(nameof(CanStopBatch));
            }
        }
    }

    public bool CanBatchUninstall => CheckedCount > 0 && !IsLoading && !IsUninstalling && !IsBatchRunning && !IsLeftoverPanelOpen;
    public bool CanStopBatch => IsBatchRunning && !_batchStopRequested;

    public int BatchPercent
    {
        get => _batchPercent;
        private set
        {
            if (_batchPercent != value)
            {
                _batchPercent = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BatchProgressText));
            }
        }
    }

    public string BatchProgressText => LocalizationService.Format("Batch.ProgressFormat", BatchPercent);

    /// <summary>"2 / 5 • Program adı" veya durdurma notu.</summary>
    public string BatchCurrentText
    {
        get => _batchCurrentText;
        private set
        {
            if (_batchCurrentText != value)
            {
                _batchCurrentText = value;
                OnPropertyChanged();
            }
        }
    }

    public IReadOnlyList<InstalledProgram> GetCheckedPrograms()
        => _allPrograms.Where(p => _checkedKeys.Contains(GetProgramKey(p))).ToList();

    public void SelectAllVisible()
    {
        foreach (var item in FilteredPrograms)
        {
            _checkedKeys.Add(GetProgramKey(item.Model));
            item.SetCheckedSilently(true);
        }

        NotifyBatchSelectionChanged();
    }

    public void ClearChecked()
    {
        _checkedKeys.Clear();
        foreach (var item in FilteredPrograms)
        {
            item.SetCheckedSilently(false);
        }

        NotifyBatchSelectionChanged();
    }

    public void RequestStopBatch()
    {
        if (!IsBatchRunning || _batchStopRequested)
        {
            return;
        }

        _batchStopRequested = true;
        BatchCurrentText = LocalizationService.Get("Batch.StopRequested");
        OnPropertyChanged(nameof(CanStopBatch));
        try
        {
            _batchCts?.Cancel();
        }
        catch
        {
        }
    }

    /// <summary>
    /// İşaretli programları sırayla kaldırır (tercihe göre sessiz), sonra kaldırılanlar için tek bir ortak kalıntı
    /// taraması yapıp kalıntı panelini açar. Hiçbiri kaldırılmadıysa yalnızca özet gösterilir.
    /// </summary>
    public async Task RunBatchUninstallAsync()
    {
        var programs = GetCheckedPrograms();
        if (programs.Count == 0 || IsBatchRunning)
        {
            return;
        }

        StatusBannerText = string.Empty;
        _batchStopRequested = false;
        _batchCts = new CancellationTokenSource();
        BatchPercent = 0;
        BatchCurrentText = string.Empty;
        IsBatchRunning = true;

        BatchUninstallResult result;
        IReadOnlyList<LeftoverCandidate> leftovers = [];
        try
        {
            var progress = new Progress<BatchUninstallProgress>(p =>
            {
                if (p.Stage == BatchUninstallStage.Uninstalling)
                {
                    // Kaldırma %0-90, ortak kalıntı taraması %90-100.
                    BatchPercent = Math.Max(BatchPercent, (int)Math.Round(p.Fraction * 90));
                    if (!_batchStopRequested)
                    {
                        BatchCurrentText = LocalizationService.Format("Batch.CurrentFormat", p.Index, p.Count, p.ProgramName);
                    }
                }
                else if (p.Stage == BatchUninstallStage.ScanningLeftovers)
                {
                    BatchPercent = Math.Max(BatchPercent, 90 + (int)Math.Round(p.Fraction * 10));
                    BatchCurrentText = LocalizationService.Format("Batch.ScanningFormat", p.Index, p.Count, p.ProgramName);
                }
            });

            result = await Batch.RunAsync(programs, PreferSilent, progress, _batchCts.Token);

            var history = UninstallServices.History;
            foreach (var removed in result.Removed)
            {
                _ = Task.Run(() => history.Record(removed));
            }

            if (result.Removed.Count > 0)
            {
                var batchKeys = new HashSet<string>(programs.Select(GetProgramKey), StringComparer.OrdinalIgnoreCase);
                var stillInstalled = _allPrograms
                    .Where(p => !batchKeys.Contains(GetProgramKey(p)))
                    .Concat(result.Items.Where(i => i.Result.Status != UninstallRunStatus.Completed).Select(i => i.Program))
                    .ToList();
                var removedList = result.Removed;
                leftovers = await Task.Run(() => BatchUninstallService.ScanCombined(
                    removedList,
                    stillInstalled,
                    (prog, others, ct) => Scanner.Scan(prog, others, ct),
                    progress));
            }

            BatchPercent = 100;
        }
        finally
        {
            _batchCts?.Dispose();
            _batchCts = null;
            IsBatchRunning = false;
        }

        // Kaldırılanlar listeden çıkacağı için işaretleri temizle; kalanlar (iptal/başarısız) işaretli kalır.
        foreach (var removed in result.Removed)
        {
            _checkedKeys.Remove(GetProgramKey(removed));
        }

        NotifyBatchSelectionChanged();
        var summary = BuildBatchSummary(result);
        StatusBannerText = summary;

        if (result.Removed.Count == 0)
        {
            await LoadAsync(forceRefresh: true);
            return;
        }

        OpenLeftoverPanel(LeftoverPanelMode.Batch, string.Empty, LocalizationService.Format("Batch.BackupName", result.Removed.Count), result.Removed.Count);
        foreach (var candidate in leftovers)
        {
            LeftoverCandidates.Add(new LeftoverItemViewModel(candidate, NotifyLeftoverSelectionChanged));
        }

        if (leftovers.Count == 0)
        {
            LeftoverResultMessage = summary;
        }

        IsScanningLeftovers = false;
        NotifyLeftoverSelectionChanged();
    }

    public static string BuildBatchSummary(BatchUninstallResult result)
    {
        var text = result.CompletedCount > 0
            ? LocalizationService.Format("Batch.SummaryRemoved", result.CompletedCount, result.SilentCount)
            : LocalizationService.Get("Batch.NothingRemoved");
        if (result.StillInstalledCount > 0) text += LocalizationService.Format("Batch.SummaryStillInstalled", result.StillInstalledCount);
        if (result.CancelledCount > 0) text += LocalizationService.Format("Batch.SummaryCancelled", result.CancelledCount);
        if (result.FailedCount > 0) text += LocalizationService.Format("Batch.SummaryFailed", result.FailedCount);
        if (result.MissingCount > 0) text += LocalizationService.Format("Batch.SummaryMissing", result.MissingCount);
        if (result.WasCancelled) text += LocalizationService.Get("Batch.SummaryStopped");
        return text;
    }

    private void OnProgramCheckedChanged(ProgramItemViewModel item)
    {
        var key = GetProgramKey(item.Model);
        if (item.IsChecked)
        {
            _checkedKeys.Add(key);
        }
        else
        {
            _checkedKeys.Remove(key);
        }

        NotifyBatchSelectionChanged();
    }

    private void NotifyBatchSelectionChanged()
    {
        OnPropertyChanged(nameof(CheckedCount));
        OnPropertyChanged(nameof(BatchBarVisibility));
        OnPropertyChanged(nameof(BatchSelectedSummary));
        OnPropertyChanged(nameof(CanBatchUninstall));
    }

    private static string GetProgramKey(InstalledProgram p)
        => $"{p.RegistryHive}|{p.RegistryView}|{p.RegistryKeyPath}|{p.DisplayName}|{p.DisplayVersion}";

    // ---------------- Zorla kaldırma ----------------

    public string ForceUninstallText => LocalizationService.Get("Forced.Button");
    public string ForceUninstallTooltip => LocalizationService.Get("Forced.Tooltip");
    public string UninstallerMissingText => LocalizationService.Get("Forced.MissingBadge");

    public bool CanForceUninstall => SelectedProgram is not null && !IsLoading && !IsUninstalling && !IsBatchRunning && !IsLeftoverPanelOpen;

    /// <summary>Seçili programın kaldırıcısı eksik/bozuk mu? (Detay panelinde uyarı gösterilir.)</summary>
    public bool SelectedUninstallerMissing
    {
        get => _selectedUninstallerMissing;
        private set
        {
            if (_selectedUninstallerMissing != value)
            {
                _selectedUninstallerMissing = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UninstallerMissingVisibility));
            }
        }
    }

    public Visibility UninstallerMissingVisibility => SelectedUninstallerMissing ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Kaldırıcıyı çalıştırmadan silinecekleri hazırlar ve kalıntı panelinde gösterir (kullanıcı seçip onaylar).</summary>
    public async Task OpenForcedUninstallAsync(InstalledProgram program)
    {
        OpenLeftoverPanel(LeftoverPanelMode.Forced, program.DisplayName, program.DisplayName, 1);

        CancelLeftoverScan();
        var scanCts = new CancellationTokenSource();
        _scanCts = scanCts;
        var token = scanCts.Token;
        var others = _allPrograms.Where(p => p != program).ToList();

        var history = UninstallServices.History;
        _ = Task.Run(() => history.Record(program));

        try
        {
            var plan = await Task.Run(() => Forced.BuildPlan(program, others, token), token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            foreach (var candidate in plan.Candidates)
            {
                LeftoverCandidates.Add(new LeftoverItemViewModel(candidate, NotifyLeftoverSelectionChanged));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            LeftoverResultMessage = LocalizationService.Get("Leftovers.ScanFailed");
        }
        finally
        {
            IsScanningLeftovers = false;
            NotifyLeftoverSelectionChanged();
        }
    }

    public static string GetBackupModeText(BackupMode mode) => LocalizationService.Get($"Backup.Mode.{mode}");

    // ---------------- İsteğe bağlı yönetici izni ----------------

    public int PendingElevationCount => _pendingElevation.Count;

    public bool IsElevating
    {
        get => _isElevating;
        private set
        {
            if (_isElevating != value)
            {
                _isElevating = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanElevate));
                OnPropertyChanged(nameof(CanDeleteSelectedLeftovers));
                OnPropertyChanged(nameof(ElevatingVisibility));
            }
        }
    }

    public bool CanElevate => PendingElevationCount > 0 && !IsElevating && !IsDeletingLeftovers;
    public Visibility ElevationOfferVisibility => PendingElevationCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ElevatingVisibility => IsElevating ? Visibility.Visible : Visibility.Collapsed;
    public string ElevationButtonText => LocalizationService.Format("Elevation.Button", PendingElevationCount);
    public string ElevationTooltip => LocalizationService.Get("Elevation.Tooltip");
    public string ElevationRunningText => LocalizationService.Get("Elevation.Running");

    /// <summary>
    /// İzin yüzünden atlanan öğeleri, kullanıcı UAC istemini onaylarsa ayrı ve arayüzsüz bir yönetici sürecinde siler.
    /// Uygulamanın kendisi yükseltilmez.
    /// </summary>
    public async Task RetryWithElevationAsync()
    {
        var items = _pendingElevation;
        if (items.Count == 0 || IsElevating)
        {
            return;
        }

        IsElevating = true;
        try
        {
            var job = new ElevatedDeleteJob(_leftoverBackupName, App.CurrentSettings.Backup, items);
            var outcome = await ElevationService.RunElevatedAsync(job);
            string message;
            if (outcome is null)
            {
                message = LocalizationService.Get("Elevation.Cancelled");
            }
            else if (outcome.Error == ElevationService.UserDeclinedError)
            {
                message = LocalizationService.Get("Elevation.Declined");
            }
            else if (outcome.Result is null)
            {
                message = LocalizationService.Get("Elevation.Failed");
            }
            else
            {
                message = LocalizationService.Get("Elevation.ResultPrefix") + DeleteProgressViewModel.BuildSummary(outcome.Result);
                CleanupShortcutFolders(items, outcome.Result);
                SetPendingElevation(ElevationService.SelectRetryCandidates(outcome.Result.Skipped));
            }

            LeftoverResultMessage = string.IsNullOrWhiteSpace(LeftoverResultMessage)
                ? message
                : $"{LeftoverResultMessage}\n\n{message}";
            StatusBannerText = message;
        }
        finally
        {
            IsElevating = false;
        }

        await LoadAsync(forceRefresh: true);
    }

    private void SetPendingElevation(IReadOnlyList<LeftoverCandidate> items)
    {
        // Zaten yönetici olarak çalışıyorsak yeniden denemenin anlamı yok.
        _pendingElevation = ElevationService.IsProcessElevated() ? [] : items;
        OnPropertyChanged(nameof(PendingElevationCount));
        OnPropertyChanged(nameof(CanElevate));
        OnPropertyChanged(nameof(ElevationOfferVisibility));
        OnPropertyChanged(nameof(ElevationButtonText));
    }

    private void CleanupShortcutFolders(IEnumerable<LeftoverCandidate> attempted, LeftoverDeleteResult result)
    {
        var skipped = new HashSet<string>(result.Skipped.Select(c => c.FullPath), StringComparer.OrdinalIgnoreCase);
        var deletedShortcuts = attempted
            .Where(c => c.Location == LeftoverLocation.Shortcut && !skipped.Contains(c.FullPath))
            .Select(c => c.FullPath)
            .ToList();
        if (deletedShortcuts.Count > 0)
        {
            Forced.RemoveEmptyShortcutFolders(deletedShortcuts);
        }
    }

    private void OpenLeftoverPanel(LeftoverPanelMode mode, string programName, string backupName, int programCount)
    {
        _leftoverMode = mode;
        _leftoverProgramName = programName;
        _leftoverBackupName = backupName;
        _batchProgramCount = programCount;
        LeftoverResultMessage = string.Empty;
        LeftoverCandidates.Clear();
        SetPendingElevation([]);
        IsLeftoverPanelOpen = true;
        IsScanningLeftovers = true;
        OnPropertyChanged(nameof(LeftoverPanelTitle));
        OnPropertyChanged(nameof(LeftoverPanelSubtitle));
        OnPropertyChanged(nameof(IsForcedMode));
        OnPropertyChanged(nameof(ForcedWarningVisibility));
    }

    public string SelectedLeftoversSummary
    {
        get
        {
            var selected = LeftoverCandidates.Where(c => c.IsChecked).ToList();
            var totalBytes = selected.Sum(c => c.SizeBytes);
            var sizeStr = totalBytes > 0 ? ByteSizeFormatter.Format(totalBytes) : "0 B";
            return LocalizationService.Format("Leftovers.SelectedSummary", selected.Count, sizeStr);
        }
    }

    public async Task LoadAsync(bool forceRefresh = false)
    {
        CancelOngoing();

        if (!forceRefresh && _cachedPrograms is not null)
        {
            _allPrograms = _cachedPrograms;
            RebuildDriveOptions();
            ApplyFilterAndSort();
            return;
        }

        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;
        IsLoading = true;

        try
        {
            var loaded = await Task.Run(() => Service.LoadPrograms(token), token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            _cachedPrograms = loaded;
            _allPrograms = loaded;
            RebuildDriveOptions();
            ApplyFilterAndSort();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<UninstallRunResult> RunSelectedUninstallAsync()
    {
        if (SelectedProgram is null)
        {
            return new UninstallRunResult(UninstallRunStatus.Failed);
        }

        var program = SelectedProgram.Model;
        StatusBannerText = string.Empty;
        IsUninstalling = true;

        try
        {
            var result = await Uninstaller.RunUninstallAsync(program);

            if (result.Status == UninstallRunStatus.Cancelled)
            {
                StatusBannerText = LocalizationService.Format("Programs.UninstallCancelled", program.DisplayName);
            }
            else if (result.Status == UninstallRunStatus.UninstallerMissing)
            {
                SelectedUninstallerMissing = true;
            }
            else if (result.Status == UninstallRunStatus.Failed)
            {
                StatusBannerText = LocalizationService.Format("Programs.UninstallFailed", program.DisplayName);
            }

            return result;
        }
        finally
        {
            IsUninstalling = false;
        }
    }

    public async Task OpenLeftoversAndScanAsync(InstalledProgram program)
    {
        OpenLeftoverPanel(LeftoverPanelMode.Single, program.DisplayName, program.DisplayName, 1);

        CancelLeftoverScan();
        var scanCts = new CancellationTokenSource();
        _scanCts = scanCts;
        var token = scanCts.Token;

        // Kaldırılan program dışındaki yüklü programlar: ortak klasörleri "Güvenli" saymamak için.
        var others = _allPrograms.Where(p => p != program).ToList();

        // "Bu belge hangi uygulamaya ait?" sorusu için kaldırma geçmişine yaz (Belgeler temizliği kullanır).
        var history = UninstallServices.History;
        _ = Task.Run(() => history.Record(program));

        try
        {
            var found = await Task.Run(() => Scanner.Scan(program, others, token), token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            foreach (var candidate in found)
            {
                LeftoverCandidates.Add(new LeftoverItemViewModel(candidate, NotifyLeftoverSelectionChanged));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            LeftoverResultMessage = LocalizationService.Get("Leftovers.ScanFailed");
        }
        finally
        {
            IsScanningLeftovers = false;
            NotifyLeftoverSelectionChanged();
        }
    }

    public async Task DeleteSelectedLeftoversAsync()
    {
        var selected = LeftoverCandidates.Where(c => c.IsChecked).Select(c => c.Candidate).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var deleteProgress = DeleteProgress.CreateProgress();
        IsDeletingLeftovers = true;

        try
        {
            LeftoverDeleteResult result;
            try
            {
                var backupName = string.IsNullOrWhiteSpace(_leftoverBackupName) ? _leftoverProgramName : _leftoverBackupName;
                var mode = App.CurrentSettings.Backup;
                result = await Task.Run(() => Backups.BackupAndDelete(backupName, selected, default, deleteProgress, mode));
            }
            catch (Exception)
            {
                // Silinenler manifest'e işlendiği için Geri alma sayfasından geri yüklenebilir.
                LeftoverCandidates.Clear();
                LeftoverResultMessage = LocalizationService.Get("Leftovers.DeleteFailed");
                StatusBannerText = LeftoverResultMessage;
                return;
            }

            CleanupShortcutFolders(selected, result);
            SetPendingElevation(ElevationService.SelectRetryCandidates(result.Skipped));

            var summary = DeleteProgressViewModel.BuildSummary(result);
            if (IsForcedMode && result.DeletedCount > 0)
            {
                summary += LocalizationService.Get("Forced.Done");
            }

            if (PendingElevationCount > 0)
            {
                summary += LocalizationService.Format("Elevation.Pending", PendingElevationCount);
            }

            LeftoverCandidates.Clear();
            LeftoverResultMessage = summary;
            StatusBannerText = summary;
        }
        finally
        {
            IsDeletingLeftovers = false;
            NotifyLeftoverSelectionChanged();
        }

        await LoadAsync(forceRefresh: true);
    }

    public async Task CloseLeftoverPanelAsync(bool refreshList = true)
    {
        CancelLeftoverScan();
        IsLeftoverPanelOpen = false;
        LeftoverCandidates.Clear();
        LeftoverResultMessage = string.Empty;
        SetPendingElevation([]);
        _leftoverMode = LeftoverPanelMode.Single;

        if (refreshList)
        {
            await LoadAsync(forceRefresh: true);
        }
    }

    private void CancelLeftoverScan()
    {
        var cts = _scanCts;
        _scanCts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch
        {
        }

        cts.Dispose();
    }

    public void CancelOngoing()
    {
        CancelLeftoverScan();

        if (_loadCts is not null)
        {
            try
            {
                _loadCts.Cancel();
            }
            catch
            {
            }

            _loadCts.Dispose();
            _loadCts = null;
        }
    }

    public void SortByColumn(ProgramSortColumn column)
    {
        if (_sortColumn == column)
        {
            _sortAscending = !_sortAscending;
        }
        else
        {
            _sortColumn = column;
            _sortAscending = column == ProgramSortColumn.Name;
        }

        NotifySortHeadersChanged();
        ApplyFilterAndSort();
    }

    private void ApplyFilterAndSort()
    {
        var previousSelectedName = SelectedProgram?.DisplayName;
        var previousSelectedVersion = SelectedProgram?.VersionText;

        var sorted = ProgramListService.FilterAndSort(ApplyCategoryFilters(_allPrograms), SearchQuery, _sortColumn, _sortAscending);

        FilteredPrograms.Clear();
        ProgramItemViewModel? restoredSelection = null;

        foreach (var program in sorted)
        {
            var vm = new ProgramItemViewModel(program, _checkedKeys.Contains(GetProgramKey(program)), OnProgramCheckedChanged);
            FilteredPrograms.Add(vm);

            if (previousSelectedName is not null &&
                string.Equals(vm.DisplayName, previousSelectedName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(vm.VersionText, previousSelectedVersion, StringComparison.OrdinalIgnoreCase))
            {
                restoredSelection = vm;
            }
        }

        SelectedProgram = restoredSelection;
        OnPropertyChanged(nameof(CountSummary));
        OnPropertyChanged(nameof(StatInstalledValue));
        OnPropertyChanged(nameof(StatTotalSizeValue));
        OnPropertyChanged(nameof(StatStaleValue));
        PruneCheckedKeys();
    }

    /// <summary>Artık yüklü olmayan programların işaretlerini bırakır.</summary>
    private void PruneCheckedKeys()
    {
        if (_checkedKeys.Count == 0)
        {
            return;
        }

        var existing = new HashSet<string>(_allPrograms.Select(GetProgramKey), StringComparer.OrdinalIgnoreCase);
        if (_checkedKeys.RemoveWhere(k => !existing.Contains(k)) > 0)
        {
            NotifyBatchSelectionChanged();
        }
        else
        {
            OnPropertyChanged(nameof(BatchSelectedSummary));
        }
    }

    private void NotifyLeftoverSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedLeftoversSummary));
        OnPropertyChanged(nameof(CanDeleteSelectedLeftovers));
        NotifyLeftoverUiChanged();
    }

    private void NotifyLeftoverUiChanged()
    {
        OnPropertyChanged(nameof(LeftoverScanningVisibility));
        OnPropertyChanged(nameof(LeftoverDeletingVisibility));
        OnPropertyChanged(nameof(LeftoverEmptyVisibility));
        OnPropertyChanged(nameof(LeftoverListVisibility));
        OnPropertyChanged(nameof(LeftoverResultVisibility));
        OnPropertyChanged(nameof(CanDeleteSelectedLeftovers));
    }

    private string BuildHeaderText(string label, ProgramSortColumn column)
    {
        if (_sortColumn != column)
        {
            return label;
        }

        return _sortAscending ? $"{label} ↑" : $"{label} ↓";
    }

    private void NotifySortHeadersChanged()
    {
        OnPropertyChanged(nameof(NameHeaderText));
        OnPropertyChanged(nameof(SizeHeaderText));
        OnPropertyChanged(nameof(InstallDateHeaderText));
        OnPropertyChanged(nameof(LastUsedHeaderText));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public enum LeftoverPanelMode
{
    Single,
    Batch,
    Forced
}

/// <summary>Disk filtresi seçeneği. Root null ise "Tüm diskler".</summary>
public sealed record DriveFilterOption(string? Root, string Label, int Count)
{
    public string DisplayText => $"{Label}  ·  {Count}";
}
