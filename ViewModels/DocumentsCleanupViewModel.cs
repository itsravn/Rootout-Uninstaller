using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;
using Rootout.Core.Programs;
using Rootout.Core.Uninstall;

namespace Rootout.ViewModels;

/// <summary>
/// "Belgeler ve oyun klasörleri" bölümü: kaldırılmış uygulamalardan kalan klasörleri, her birinin hangi
/// uygulamaya bağlı olduğu ve neden listelendiğiyle gösterir. Silme her zaman önce yedekler (BackupService).
/// </summary>
public sealed class DocumentsCleanupViewModel : INotifyPropertyChanged
{
    private CancellationTokenSource? _cts;
    private bool _isScanning;
    private bool _isDeleting;
    private bool _hasScanned;
    private int _scanPercent;
    private string _resultMessage = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<DocumentLeftoverItemViewModel> Items { get; } = [];

    public string TitleText => LocalizationService.Get("Docs.Title");
    public string SubtitleText => LocalizationService.Get("Docs.Subtitle");
    public string ScanButtonText => LocalizationService.Get("Docs.Scan");
    public string ScanningText => LocalizationService.Format("Docs.ScanningPercent", ScanPercent);

    /// <summary>Taramanın gerçek ilerlemesi (0-100): %10 program/geçmiş okuma, kalanı klasör taraması.</summary>
    public int ScanPercent
    {
        get => _scanPercent;
        private set
        {
            if (_scanPercent != value)
            {
                _scanPercent = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ScanningText));
            }
        }
    }
    public string DeletingText => LocalizationService.Get("Docs.Deleting");

    /// <summary>Yedekle+sil ilerlemesi (yüzde ve işlenen öğe).</summary>
    public DeleteProgressViewModel DeleteProgress { get; } = new();
    public string EmptyText => LocalizationService.Get("Docs.Empty");
    public string NotScannedText => LocalizationService.Get("Docs.NotScanned");
    public string DeleteSelectedText => LocalizationService.Get("Docs.DeleteSelected");

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (_isScanning != value)
            {
                _isScanning = value;
                OnPropertyChanged();
                NotifyUi();
            }
        }
    }

    public bool IsDeleting
    {
        get => _isDeleting;
        private set
        {
            if (_isDeleting != value)
            {
                _isDeleting = value;
                OnPropertyChanged();
                NotifyUi();
            }
        }
    }

    public string ResultMessage
    {
        get => _resultMessage;
        private set
        {
            if (_resultMessage != value)
            {
                _resultMessage = value;
                OnPropertyChanged();
                NotifyUi();
            }
        }
    }

    public bool CanScan => !IsScanning && !IsDeleting;
    public bool CanDeleteSelected => !IsScanning && !IsDeleting && Items.Any(i => i.IsChecked);

    public Visibility ScanningVisibility => IsScanning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeletingVisibility => IsDeleting ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NotScannedVisibility => !_hasScanned && !IsScanning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => _hasScanned && !IsScanning && !IsDeleting && Items.Count == 0 && string.IsNullOrEmpty(ResultMessage)
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility ListVisibility => !IsScanning && Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ResultVisibility => !string.IsNullOrWhiteSpace(ResultMessage) ? Visibility.Visible : Visibility.Collapsed;

    public string SelectedSummary
    {
        get
        {
            var selected = Items.Where(i => i.IsChecked).ToList();
            var bytes = selected.Sum(i => i.SizeBytes);
            return LocalizationService.Format("Leftovers.SelectedSummary", selected.Count, bytes > 0 ? ByteSizeFormatter.Format(bytes) : "0 B");
        }
    }

    public async Task ScanAsync(bool keepResultMessage = false)
    {
        Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;

        if (!keepResultMessage)
        {
            ResultMessage = string.Empty;
        }

        Items.Clear();
        ScanPercent = 0;
        IsScanning = true;

        // Progress<T> UI iş parçacığında oluşturulduğu için bildirimler UI'a geri taşınır.
        IProgress<double> progress = new Progress<double>(value =>
        {
            if (!token.IsCancellationRequested)
            {
                ScanPercent = Math.Max(ScanPercent, (int)Math.Round(value * 100));
            }
        });

        try
        {
            var found = await Task.Run(() =>
            {
                var installed = new ProgramListService().LoadPrograms(token);
                progress.Report(0.07);
                var history = BuildHistory(token);
                progress.Report(0.10);
                return UninstallServices.Orphans.Scan(installed, history, token, new SynchronousProgress(v => progress.Report(0.10 + (0.90 * v))));
            }, token);

            if (token.IsCancellationRequested)
            {
                return;
            }

            foreach (var item in found)
            {
                Items.Add(new DocumentLeftoverItemViewModel(item, NotifySelectionChanged));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            ResultMessage = LocalizationService.Get("Docs.ScanFailed");
        }
        finally
        {
            _hasScanned = true;
            IsScanning = false;
            NotifySelectionChanged();
        }
    }

    public async Task DeleteSelectedAsync()
    {
        var selected = Items.Where(i => i.IsChecked).Select(i => i.Item.ToCandidate()).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var deleteProgress = DeleteProgress.CreateProgress();
        IsDeleting = true;
        try
        {
            LeftoverDeleteResult result;
            try
            {
                var backupName = LocalizationService.Get("Docs.BackupName");
                result = await Task.Run(() => UninstallServices.Backups.BackupAndDelete(backupName, selected, default, deleteProgress, App.CurrentSettings.Backup));
            }
            catch (Exception)
            {
                Items.Clear();
                ResultMessage = LocalizationService.Get("Leftovers.DeleteFailed");
                return;
            }

            var summary = DeleteProgressViewModel.BuildSummary(result);

            ResultMessage = summary;
        }
        finally
        {
            IsDeleting = false;
        }

        await ScanAsync(keepResultMessage: true);
    }

    public void Cancel()
    {
        var cts = _cts;
        _cts = null;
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

    /// <summary>Kaldırma geçmişi + Geri alma yedeklerindeki program adları (eski kaldırmalar için de kanıt).</summary>
    private static List<UninstalledProgramRecord> BuildHistory(CancellationToken token)
    {
        var list = UninstallServices.History.Load().ToList();
        var ownBackupName = LocalizationService.Get("Docs.BackupName");

        try
        {
            foreach (var backup in UninstallServices.Backups.ListBackups(token))
            {
                if (backup.IsCorrupt ||
                    string.Equals(backup.ProgramName, ownBackupName, StringComparison.OrdinalIgnoreCase) ||
                    list.Any(r => string.Equals(r.DisplayName, backup.ProgramName, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                list.Add(new UninstalledProgramRecord(backup.ProgramName, string.Empty, string.Empty, backup.CreatedAtUtc, "Backup"));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Yedek listesi okunamazsa yalnızca kaldırma geçmişiyle devam edilir.
        }

        return list;
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedSummary));
        NotifyUi();
    }

    private void NotifyUi()
    {
        OnPropertyChanged(nameof(CanScan));
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(ScanningVisibility));
        OnPropertyChanged(nameof(DeletingVisibility));
        OnPropertyChanged(nameof(NotScannedVisibility));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(ListVisibility));
        OnPropertyChanged(nameof(ResultVisibility));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>Arka plan iş parçacığında doğrudan çağrılan IProgress (UI'a taşıma dıştaki Progress&lt;T&gt; ile yapılır).</summary>
internal sealed class SynchronousProgress(Action<double> report) : IProgress<double>
{
    public void Report(double value) => report(value);
}
