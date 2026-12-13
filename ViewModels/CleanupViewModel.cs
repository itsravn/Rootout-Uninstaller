using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;

namespace Rootout.ViewModels;

public sealed class CleanupViewModel : INotifyPropertyChanged
{
    private CancellationTokenSource? _pageCts;
    private string _lastCleanupSummary = string.Empty;

    public CleanupViewModel()
    {
        Categories = new ObservableCollection<CleanupCategoryItemViewModel>();

        foreach (var category in CleanupRegistry.CreateDefaultCategories())
        {
            Categories.Add(new CleanupCategoryItemViewModel(
                category,
                ResolveIconGlyph(category.Id),
                CleanCategoryAsync));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<CleanupCategoryItemViewModel> Categories { get; }

    public string TitleText => LocalizationService.Get("Cleanup.Title");
    public string SubtitleText => LocalizationService.Get("Cleanup.Subtitle");

    public string LastCleanupSummary
    {
        get => _lastCleanupSummary;
        private set
        {
            if (_lastCleanupSummary != value)
            {
                _lastCleanupSummary = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LastCleanupVisibility));
            }
        }
    }

    public Visibility LastCleanupVisibility => !string.IsNullOrWhiteSpace(LastCleanupSummary)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public async Task StartScanAllAsync()
    {
        CancelOngoing();
        _pageCts = new CancellationTokenSource();
        var token = _pageCts.Token;
        var cutoff = DateTime.UtcNow - CleanupRegistry.DefaultAgeThreshold;

        var tasks = Categories.Select(item => item.ScanAsync(cutoff, token)).ToArray();
        await Task.WhenAll(tasks);
    }

    public void CancelOngoing()
    {
        if (_pageCts is not null)
        {
            try
            {
                _pageCts.Cancel();
            }
            catch
            {
            }

            _pageCts.Dispose();
            _pageCts = null;
        }
    }

    private async Task CleanCategoryAsync(CleanupCategoryItemViewModel item)
    {
        _pageCts ??= new CancellationTokenSource();
        var token = _pageCts.Token;
        var cutoff = DateTime.UtcNow - CleanupRegistry.DefaultAgeThreshold;

        var result = await item.CleanAsync(cutoff, token);
        if (result is null || token.IsCancellationRequested)
        {
            return;
        }

        var cleanedFormatted = result.Bytes > 0 ? ByteSizeFormatter.Format(result.Bytes) : "0 B";
        LastCleanupSummary = LocalizationService.Format("Cleanup.LastSummary", cleanedFormatted, result.Skipped);

        await item.ScanAsync(DateTime.UtcNow - CleanupRegistry.DefaultAgeThreshold, token);
    }

    private static string ResolveIconGlyph(string categoryId) => categoryId switch
    {
        "user-temp" => "\uE74D",
        "thumbnails" => "\uEB9F",
        "browser-cache" => "\uE774",
        "wer" => "\uE9D9",
        "archive-leftovers" => "\uE8B7",
        _ => "\uEA99"
    };

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
