using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;
using Rootout.Core.Programs;

namespace Rootout.ViewModels;

public sealed class ProgramItemViewModel : INotifyPropertyChanged
{
    // Avatar renkleri: listede programları baş harfleriyle ayırt etmek için sabit, okunaklı bir palet.
    private static readonly Color[] AvatarPalette =
    [
        Color.FromArgb(255, 0x2E, 0xCC, 0x71),
        Color.FromArgb(255, 0x34, 0x98, 0xDB),
        Color.FromArgb(255, 0x9B, 0x59, 0xB6),
        Color.FromArgb(255, 0xE6, 0x7E, 0x22),
        Color.FromArgb(255, 0x1A, 0xBC, 0x9C),
        Color.FromArgb(255, 0xE7, 0x4C, 0x3C),
        Color.FromArgb(255, 0x5C, 0x6B, 0xC0),
        Color.FromArgb(255, 0xD8, 0x1B, 0x60),
        Color.FromArgb(255, 0x00, 0x96, 0x88),
        Color.FromArgb(255, 0x8D, 0x6E, 0x63)
    ];

    private bool _isSelected;
    private bool _isChecked;
    private ImageSource? _icon;
    private bool _iconRequested;
    private readonly Action<ProgramItemViewModel>? _onCheckedChanged;

    /// <param name="isChecked">Toplu kaldırma için işaretli mi (liste yeniden oluşturulunca korunur).</param>
    /// <param name="onCheckedChanged">İşaret değişince çağrılır.</param>
    public ProgramItemViewModel(InstalledProgram model, bool isChecked = false, Action<ProgramItemViewModel>? onCheckedChanged = null)
    {
        Model = model;
        _isChecked = isChecked;
        _onCheckedChanged = onCheckedChanged;
        var culture = LocalizationService.GetCulture();
        SizeText = model.EstimatedSizeBytes is > 0
            ? ByteSizeFormatter.Format(model.EstimatedSizeBytes.Value)
            : "—";
        InstallDateText = model.InstallDate.HasValue
            ? model.InstallDate.Value.ToString("dd.MM.yyyy", culture)
            : "—";
        LastUsedText = LastUsedFormatter.Format(model.LastUsed);
        LastUsedTooltip = model.LastUsed.HasValue
            ? model.LastUsed.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm", culture)
            : LocalizationService.Get("Programs.LastUsedNotFound");
        LastUsedSourceText = string.IsNullOrWhiteSpace(model.LastUsedSource) ? "—" : model.LastUsedSource;
        PublisherText = string.IsNullOrWhiteSpace(model.Publisher) ? "—" : model.Publisher;
        VersionText = string.IsNullOrWhiteSpace(model.DisplayVersion) ? "—" : model.DisplayVersion;
        InstallLocationText = string.IsNullOrWhiteSpace(model.InstallLocation) ? "—" : model.InstallLocation;
        Initials = BuildInitials(model.DisplayName);
        AvatarColor = PickAvatarColor(model.DisplayName);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public InstalledProgram Model { get; }
    public string DisplayName => Model.DisplayName;
    public string PublisherText { get; }
    public string VersionText { get; }
    public string SizeText { get; }
    public string InstallDateText { get; }
    public string LastUsedText { get; }
    public string LastUsedTooltip { get; }
    public string LastUsedSourceText { get; }
    public string InstallLocationText { get; }
    public string Initials { get; }
    public Color AvatarColor { get; }

    /// <summary>Programın kendi simgesi; yüklenene kadar (veya bulunamazsa) null ve baş harf avatarı görünür.</summary>
    public ImageSource? Icon
    {
        get => _icon;
        private set
        {
            if (!ReferenceEquals(_icon, value))
            {
                _icon = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IconVisibility));
                OnPropertyChanged(nameof(InitialsVisibility));
            }
        }
    }

    public Visibility IconVisibility => Icon is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InitialsVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Simgeyi bir kez, UI iş parçacığından tembel olarak yükler (liste satırı görünür olduğunda).</summary>
    public async void EnsureIconLoaded()
    {
        if (_iconRequested)
        {
            return;
        }

        _iconRequested = true;
        try
        {
            Icon = await ProgramIconLoader.LoadAsync(Model);
        }
        catch (Exception)
        {
            // Simge yüklenemezse baş harf avatarı kalır.
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedOverlayVisibility));
            }
        }
    }

    public Visibility SelectedOverlayVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Toplu kaldırma için satırdaki onay kutusu.</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked != value)
            {
                _isChecked = value;
                OnPropertyChanged();
                _onCheckedChanged?.Invoke(this);
            }
        }
    }

    /// <summary>İşareti, geri çağrıyı tetiklemeden ayarlar (toplu seç/temizle sırasında).</summary>
    internal void SetCheckedSilently(bool value)
    {
        if (_isChecked != value)
        {
            _isChecked = value;
            OnPropertyChanged(nameof(IsChecked));
        }
    }

    private static string BuildInitials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "?";
        }

        var words = name.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => char.IsLetterOrDigit(w[0]))
            .ToArray();
        if (words.Length == 0)
        {
            return name.Trim()[..1].ToUpperInvariant();
        }

        var first = char.ToUpperInvariant(words[0][0]);
        return words.Length > 1 && char.IsLetter(words[1][0])
            ? $"{first}{char.ToUpperInvariant(words[1][0])}"
            : first.ToString();
    }

    private static Color PickAvatarColor(string? name)
    {
        // string.GetHashCode süreçten sürece değiştiği için basit, kararlı bir özet kullanılır.
        var hash = 0;
        foreach (var ch in name ?? string.Empty)
        {
            hash = unchecked((hash * 31) + ch);
        }

        return AvatarPalette[(int)((uint)hash % (uint)AvatarPalette.Length)];
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
