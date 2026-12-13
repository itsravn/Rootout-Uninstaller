using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;
using Rootout.Core.Uninstall;

namespace Rootout.ViewModels;

public sealed class DocumentLeftoverItemViewModel : INotifyPropertyChanged
{
    private readonly Action _onSelectionChanged;
    private bool _isChecked;

    public DocumentLeftoverItemViewModel(OrphanItem item, Action onSelectionChanged)
    {
        Item = item;
        _onSelectionChanged = onSelectionChanged;
        _isChecked = item.Risk == LeftoverRisk.Safe;

        SizeText = item.SizeBytes > 0 ? ByteSizeFormatter.Format(item.SizeBytes) : "0 B";
        RiskText = item.Risk == LeftoverRisk.Safe
            ? LocalizationService.Get("Leftovers.RiskSafe")
            : LocalizationService.Get("Leftovers.RiskUncertain");
        CategoryText = item.Category == OrphanCategory.Documents
            ? LocalizationService.Get("Docs.CategoryDocuments")
            : LocalizationService.Get("Docs.CategoryGameLibrary");
        OwnerText = LocalizationService.Format("Docs.OwnerFormat", new object[] { item.OwnerName });
        IconGlyph = item.Category == OrphanCategory.Documents ? "\uE8A5" : "\uE7FC";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public OrphanItem Item { get; }
    public string FullPath => Item.FullPath;
    public string ReasonText => Item.Reason;
    public string OwnerText { get; }
    public string CategoryText { get; }
    public string SizeText { get; }
    public string RiskText { get; }
    public string IconGlyph { get; }
    public long SizeBytes => Item.SizeBytes;

    public Visibility SafeBadgeVisibility => Item.Risk == LeftoverRisk.Safe ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UncertainBadgeVisibility => Item.Risk == LeftoverRisk.Uncertain ? Visibility.Visible : Visibility.Collapsed;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked != value)
            {
                _isChecked = value;
                OnPropertyChanged();
                _onSelectionChanged();
            }
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
