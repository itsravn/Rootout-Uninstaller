using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Microsoft.UI.Xaml;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;

namespace Rootout.ViewModels;

public sealed class CleanupCategoryItemViewModel : INotifyPropertyChanged
{
    private readonly CleanupCategory _category;
    private readonly Func<CleanupCategoryItemViewModel, Task> _cleanAction;
    private readonly AsyncRelayCommand _cleanCommand;

    private bool _isScanning;
    private bool _isCleaning;
    private long _scannedBytes;
    private string _sizeText = LocalizationService.Get("Format.Clean");
    private string _fileCountText = string.Empty;
    private string _statusMessage = string.Empty;

    public CleanupCategoryItemViewModel(
        CleanupCategory category,
        string iconGlyph,
        Func<CleanupCategoryItemViewModel, Task> cleanAction)
    {
        _category = category;
        IconGlyph = iconGlyph;
        _cleanAction = cleanAction;
        _cleanCommand = new AsyncRelayCommand(() => _cleanAction(this), () => CanClean);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public CleanupCategory Category => _category;
    public string Name => LocalizationService.Get($"Cleanup.Cat.{_category.Id}.Name");
    public string Description => LocalizationService.Get($"Cleanup.Cat.{_category.Id}.Desc");
    public string ScanningText => LocalizationService.Get("Cleanup.Scanning");
    public string CleanButtonText => LocalizationService.Get("Cleanup.CleanButton");
    public string IconGlyph { get; }
    public ICommand CleanCommand => _cleanCommand;

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                RaiseStateChanged();
            }
        }
    }

    public bool IsCleaning
    {
        get => _isCleaning;
        private set
        {
            if (SetProperty(ref _isCleaning, value))
            {
                RaiseStateChanged();
            }
        }
    }

    public string SizeText
    {
        get => _sizeText;
        private set => SetProperty(ref _sizeText, value);
    }

    public string FileCountText
    {
        get => _fileCountText;
        private set
        {
            if (SetProperty(ref _fileCountText, value))
            {
                OnPropertyChanged(nameof(FileCountVisibility));
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                OnPropertyChanged(nameof(StatusMessageVisibility));
            }
        }
    }

    public bool CanClean => !IsScanning && !IsCleaning && _scannedBytes > 0;

    public Visibility ScanningVisibility => IsScanning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ResultVisibility => !IsScanning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FileCountVisibility => !IsScanning && _scannedBytes > 0 && !string.IsNullOrEmpty(FileCountText)
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility CleanButtonVisibility => !IsCleaning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CleaningProgressVisibility => IsCleaning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusMessageVisibility => !string.IsNullOrWhiteSpace(StatusMessage)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public async Task ScanAsync(DateTime cutoff, CancellationToken cancellationToken)
    {
        IsScanning = true;

        try
        {
            var result = await Task.Run(() => _category.Scan(cutoff, cancellationToken), cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            _scannedBytes = result.Bytes;
            SizeText = ByteSizeFormatter.Format(result.Bytes);
            FileCountText = result.Bytes > 0
                ? LocalizationService.Format("Cleanup.FilesCount", result.Files)
                : string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsScanning = false;
        }
    }

    public async Task<ScanResult?> CleanAsync(DateTime cutoff, CancellationToken cancellationToken)
    {
        if (!CanClean)
        {
            return null;
        }

        IsCleaning = true;

        try
        {
            var result = await Task.Run(() => _category.Clean(cutoff, cancellationToken), cancellationToken);
            var cleanedFormatted = result.Bytes > 0 ? ByteSizeFormatter.Format(result.Bytes) : "0 B";
            StatusMessage = LocalizationService.Format("Cleanup.ItemResult", cleanedFormatted, result.Skipped);
            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            IsCleaning = false;
        }
    }

    private void RaiseStateChanged()
    {
        OnPropertyChanged(nameof(CanClean));
        OnPropertyChanged(nameof(ScanningVisibility));
        OnPropertyChanged(nameof(ResultVisibility));
        OnPropertyChanged(nameof(FileCountVisibility));
        OnPropertyChanged(nameof(CleanButtonVisibility));
        OnPropertyChanged(nameof(CleaningProgressVisibility));
        _cleanCommand.RaiseCanExecuteChanged();
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private sealed class AsyncRelayCommand : ICommand
    {
        private readonly Func<Task> _execute;
        private readonly Func<bool> _canExecute;

        public AsyncRelayCommand(Func<Task> execute, Func<bool> canExecute)
        {
            _execute = execute;
            _canExecute = canExecute;
        }

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => _canExecute();

        public async void Execute(object? parameter)
        {
            if (!CanExecute(parameter))
            {
                return;
            }

            await _execute();
        }

        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
