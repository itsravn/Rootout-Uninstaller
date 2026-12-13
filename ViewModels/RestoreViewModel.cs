using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;
using Rootout.Core.Uninstall;

namespace Rootout.ViewModels;

public sealed class BackupItemViewModel : INotifyPropertyChanged
{
    private bool _isWorking;
    private bool _isRestored;
    private string _statusMessage = string.Empty;

    public BackupItemViewModel(BackupEntry entry)
    {
        Entry = entry;
        var culture = LocalizationService.GetCulture();
        DateText = entry.CreatedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", culture);

        var sizeStr = entry.TotalBytes > 0 ? ByteSizeFormatter.Format(entry.TotalBytes) : "0 B";
        MetaText = entry.IsCorrupt
            ? $"{DateText} • {LocalizationService.Get("Restore.CorruptBadge")}"
            : $"{DateText} • {LocalizationService.Format("Restore.ItemsAndSize", entry.ItemCount, sizeStr)}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public BackupEntry Entry { get; }
    public string ProgramName => Entry.ProgramName;
    public string DateText { get; }
    public string MetaText { get; }
    public bool IsCorrupt => Entry.IsCorrupt;
    public string RestoreButtonText => LocalizationService.Get("Restore.RestoreButton");
    public string DeleteButtonText => LocalizationService.Get("Restore.DeleteButton");
    public string CorruptBadgeText => LocalizationService.Get("Restore.CorruptBadge");
    public string RestoredBadgeText => LocalizationService.Get("Restore.RestoredBadge");
    public string AdminBadgeText => LocalizationService.Get("Restore.AdminBadge");
    public bool IsProtected => Entry.IsProtected;
    public Visibility AdminBadgeVisibility => IsProtected ? Visibility.Visible : Visibility.Collapsed;

    public bool IsWorking
    {
        get => _isWorking;
        set
        {
            if (_isWorking != value)
            {
                _isWorking = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanRestore));
                OnPropertyChanged(nameof(CanDelete));
                OnPropertyChanged(nameof(WorkingVisibility));
                OnPropertyChanged(nameof(ButtonsVisibility));
            }
        }
    }

    public bool IsRestored
    {
        get => _isRestored;
        set
        {
            if (_isRestored != value)
            {
                _isRestored = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RestoredBadgeVisibility));
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (_statusMessage != value)
            {
                _statusMessage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusMessageVisibility));
            }
        }
    }

    public bool CanRestore => !IsCorrupt && !IsWorking;
    public bool CanDelete => !IsWorking;
    public double RowOpacity => IsCorrupt ? 0.65 : 1.0;

    public Visibility CorruptBadgeVisibility => IsCorrupt ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RestoredBadgeVisibility => IsRestored ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WorkingVisibility => IsWorking ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ButtonsVisibility => !IsWorking ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusMessageVisibility => !string.IsNullOrWhiteSpace(StatusMessage) ? Visibility.Visible : Visibility.Collapsed;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class RestoreViewModel : INotifyPropertyChanged
{
    // Programlar sayfasıyla aynı servis: eski addan (cbaUninstaller) kalan yedekler ve yönetici izniyle silinenlerin
    // korumalı depodaki yedekleri de listelenir.
    private static BackupService Backups => UninstallServices.Backups;

    private CancellationTokenSource? _loadCts;
    private bool _isLoading;
    private long _totalBytes;
    private string _bannerText = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<BackupItemViewModel> Items { get; } = [];

    public string TitleText => LocalizationService.Get("Restore.Title");
    public string LoadingText => LocalizationService.Get("Restore.Loading");
    public string EmptyText => LocalizationService.Get("Restore.Empty");

    public string TotalSizeText
    {
        get
        {
            var formatted = _totalBytes > 0 ? ByteSizeFormatter.Format(_totalBytes) : "0 B";
            return LocalizationService.Format("Restore.TotalSizeFormat", formatted);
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
                NotifyVisibilityChanged();
            }
        }
    }

    public string BannerText
    {
        get => _bannerText;
        private set
        {
            if (_bannerText != value)
            {
                _bannerText = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BannerVisibility));
            }
        }
    }

    public Visibility LoadingVisibility => IsLoading ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => !IsLoading && Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ListVisibility => !IsLoading && Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BannerVisibility => !string.IsNullOrWhiteSpace(BannerText) ? Visibility.Visible : Visibility.Collapsed;

    public async Task LoadAsync()
    {
        CancelOngoing();
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;

        IsLoading = true;
        BannerText = string.Empty;

        try
        {
            var entries = await Task.Run(() => Backups.ListBackups(token), token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            Items.Clear();
            long total = 0;
            foreach (var entry in entries)
            {
                Items.Add(new BackupItemViewModel(entry));
                total += entry.TotalBytes;
            }

            _totalBytes = total;
            OnPropertyChanged(nameof(TotalSizeText));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsLoading = false;
            NotifyVisibilityChanged();
        }
    }

    public async Task RestoreItemAsync(BackupItemViewModel item)
    {
        if (!item.CanRestore)
        {
            return;
        }

        item.IsWorking = true;
        BannerText = string.Empty;

        try
        {
            BackupRestoreResult result;
            if (item.IsProtected && !ElevationService.IsProcessElevated())
            {
                // Korumalı depodaki yedek: yönetici izniyle, ayrı ve arayüzsüz süreçte geri yüklenir.
                var outcome = await ElevationService.RunElevatedAsync(new ElevatedDeleteJob(
                    item.ProgramName, BackupMode.Always, [], ElevatedJobKind.RestoreBackup, item.Entry.FolderPath));
                if (outcome is null)
                {
                    item.StatusMessage = LocalizationService.Get("Restore.AdminCancelled");
                    return;
                }

                if (outcome.Restore is null)
                {
                    item.StatusMessage = LocalizationService.Get(outcome.Error == ElevationService.UserDeclinedError ? "Elevation.Declined" : "Restore.AdminFailed");
                    return;
                }

                result = outcome.Restore;
            }
            else
            {
                result = await Task.Run(() => Backups.Restore(item.Entry.FolderPath));
            }

            if (result.FailedCount > 0)
            {
                item.StatusMessage = LocalizationService.Format("Restore.FailedFormat", result.RestoredCount, result.FailedCount);
            }
            else if (result.SkippedConflictCount > 0)
            {
                item.StatusMessage = LocalizationService.Format(
                    "Restore.ResultFormat",
                    result.RestoredCount,
                    result.SkippedConflictCount);
            }
            else
            {
                item.StatusMessage = LocalizationService.Format("Restore.ResultSuccess", result.RestoredCount);
            }

            if (result.RestoredCount > 0 && result.FailedCount == 0 && result.SkippedConflictCount == 0)
            {
                item.IsRestored = true;
            }
        }
        finally
        {
            item.IsWorking = false;
        }
    }

    public async Task DeleteItemAsync(BackupItemViewModel item)
    {
        if (!item.CanDelete)
        {
            return;
        }

        item.IsWorking = true;
        try
        {
            bool deleted;
            if (item.IsProtected && !ElevationService.IsProcessElevated())
            {
                var outcome = await ElevationService.RunElevatedAsync(new ElevatedDeleteJob(
                    item.ProgramName, BackupMode.Always, [], ElevatedJobKind.DeleteBackup, item.Entry.FolderPath));
                deleted = outcome?.BackupDeleted == true;
                if (!deleted)
                {
                    item.StatusMessage = LocalizationService.Get(outcome is null ? "Restore.AdminCancelled" : outcome.Error == ElevationService.UserDeclinedError ? "Elevation.Declined" : "Restore.AdminFailed");
                }
            }
            else
            {
                deleted = await Task.Run(() => Backups.DeleteBackup(item.Entry.FolderPath));
            }
            if (deleted)
            {
                Items.Remove(item);
                _totalBytes = Math.Max(0, _totalBytes - item.Entry.TotalBytes);
                OnPropertyChanged(nameof(TotalSizeText));
                BannerText = LocalizationService.Get("Restore.DeletedInfo");
                NotifyVisibilityChanged();
            }
        }
        finally
        {
            item.IsWorking = false;
        }
    }

    public void CancelOngoing()
    {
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

    private void NotifyVisibilityChanged()
    {
        OnPropertyChanged(nameof(LoadingVisibility));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(ListVisibility));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
