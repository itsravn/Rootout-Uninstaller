using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;
using Rootout.Core.Uninstall;

namespace Rootout.ViewModels;

public sealed class LeftoverItemViewModel : INotifyPropertyChanged
{
    private readonly Action _onSelectionChanged;
    private bool _isChecked;

    public LeftoverItemViewModel(LeftoverCandidate candidate, Action onSelectionChanged)
    {
        Candidate = candidate;
        _onSelectionChanged = onSelectionChanged;
        _isChecked = candidate.Risk == LeftoverRisk.Safe;

        IconGlyph = candidate.Kind switch
        {
            LeftoverKind.Folder => "\uE8B7",
            LeftoverKind.File => "\uE8A5",
            LeftoverKind.RegistryKey => "\uE8D7",
            _ => "\uE8A5"
        };

        SizeText = candidate.Kind == LeftoverKind.RegistryKey
            ? LocalizationService.Get("Leftovers.RegistryKey")
            : candidate.SizeBytes > 0
                ? ByteSizeFormatter.Format(candidate.SizeBytes)
                : "0 B";

        RiskText = candidate.Risk == LeftoverRisk.Safe
            ? LocalizationService.Get("Leftovers.RiskSafe")
            : LocalizationService.Get("Leftovers.RiskUncertain");

        LocationText = LocalizationService.Get($"Leftovers.Location.{candidate.Location}");
        OwnerText = string.IsNullOrWhiteSpace(candidate.Owner)
            ? LocationText
            : LocalizationService.Format("Leftovers.OwnerFormat", new object[] { candidate.Owner, LocationText });
        NoteText = candidate.Note ?? string.Empty;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LeftoverCandidate Candidate { get; }
    public string FullPath => Candidate.FullPath;
    public string IconGlyph { get; }
    public string SizeText { get; }
    public string RiskText { get; }
    public long SizeBytes => Candidate.SizeBytes;

    /// <summary>Konum türü (Kurulum klasörü, Oyun kütüphanesi, Belgeler…).</summary>
    public string LocationText { get; }

    /// <summary>"Bağlı: &lt;program&gt; · &lt;konum&gt;"</summary>
    public string OwnerText { get; }

    /// <summary>Neden aday olduğu / neden "Emin değilim" sayıldığı.</summary>
    public string NoteText { get; }

    public Visibility NoteVisibility => string.IsNullOrWhiteSpace(NoteText) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility SafeBadgeVisibility => Candidate.Risk == LeftoverRisk.Safe ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UncertainBadgeVisibility => Candidate.Risk == LeftoverRisk.Uncertain ? Visibility.Visible : Visibility.Collapsed;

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
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
