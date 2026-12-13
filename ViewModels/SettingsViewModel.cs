using Rootout.Core;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Rootout.Core.Localization;
using Rootout.Core.Settings;
using Rootout.Core.Uninstall;

namespace Rootout.ViewModels;

public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private readonly string _initialLanguage;
    private int _selectedThemeIndex;
    private int _selectedLanguageIndex;
    private bool _showRestartNote;
    private int _selectedBackupIndex;

    public SettingsViewModel()
    {
        var current = App.CurrentSettings;
        _initialLanguage = current.Language;

        _selectedThemeIndex = current.Theme switch
        {
            AppThemeMode.System => 0,
            AppThemeMode.Dark => 1,
            AppThemeMode.Light => 2,
            _ => 0
        };

        _selectedBackupIndex = current.Backup switch
        {
            BackupMode.Always => 1,
            BackupMode.Off => 2,
            _ => 0
        };

        _selectedLanguageIndex = string.Equals(current.Language, "en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        var versionStr = version is not null ? $"{version.Major}.{version.Minor}.{version.Build}" : "1.0.0";
        VersionText = LocalizationService.Format("Settings.VersionFormat", versionStr);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string TitleText => LocalizationService.Get("Settings.Title");
    public string ThemeHeaderText => LocalizationService.Get("Settings.ThemeHeader");
    public string ThemeDescText => LocalizationService.Get("Settings.ThemeDesc");
    public string LanguageHeaderText => LocalizationService.Get("Settings.LanguageHeader");
    public string LanguageDescText => LocalizationService.Get("Settings.LanguageDesc");
    public string LanguageRestartNoteText => LocalizationService.Get("Settings.LanguageRestartNote");
    public string ShortcutsHeaderText => LocalizationService.Get("Settings.ShortcutsHeader");
    public string OpenBackupFolderText => LocalizationService.Get("Settings.OpenBackupFolder");
    public string OpenLogsFolderText => LocalizationService.Get("Settings.OpenLogsFolder");
    public string AboutHeaderText => LocalizationService.Get("Settings.AboutHeader");
    public string VersionText { get; }

    public IReadOnlyList<string> ThemeOptions { get; } =
    [
        LocalizationService.Get("Settings.ThemeSystem"),
        LocalizationService.Get("Settings.ThemeDark"),
        LocalizationService.Get("Settings.ThemeLight")
    ];

    public string BackupHeaderText => LocalizationService.Get("Settings.BackupHeader");
    public string BackupDescText => LocalizationService.Get("Settings.BackupDesc");

    public IReadOnlyList<string> BackupOptions { get; } =
    [
        LocalizationService.Get("Settings.BackupSmart"),
        LocalizationService.Get("Settings.BackupAlways"),
        LocalizationService.Get("Settings.BackupOff")
    ];

    /// <summary>Seçili moda göre kuralların açıklaması (Akıllı / Her zaman / Kapalı).</summary>
    public string BackupModeDetailText => _selectedBackupIndex switch
    {
        1 => LocalizationService.Get("Settings.BackupAlwaysDetail"),
        2 => LocalizationService.Get("Settings.BackupOffDetail"),
        _ => LocalizationService.Get("Settings.BackupSmartDetail")
    };

    public string BackupOffDetailShortText => LocalizationService.Get("Settings.BackupOffWarning");

    public Visibility BackupOffWarningVisibility => _selectedBackupIndex == 2 ? Visibility.Visible : Visibility.Collapsed;

    public int SelectedBackupIndex
    {
        get => _selectedBackupIndex;
        set
        {
            if (_selectedBackupIndex != value && value is >= 0 and <= 2)
            {
                _selectedBackupIndex = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BackupModeDetailText));
                OnPropertyChanged(nameof(BackupOffWarningVisibility));
                App.SetBackupMode(SelectedBackupMode);
                SaveCurrentSettings();
            }
        }
    }

    private BackupMode SelectedBackupMode => _selectedBackupIndex switch
    {
        1 => BackupMode.Always,
        2 => BackupMode.Off,
        _ => BackupMode.Smart
    };

    public IReadOnlyList<string> LanguageOptions { get; } =
    [
        "Türkçe",
        "English"
    ];

    public int SelectedThemeIndex
    {
        get => _selectedThemeIndex;
        set
        {
            if (_selectedThemeIndex != value && value is >= 0 and <= 2)
            {
                _selectedThemeIndex = value;
                OnPropertyChanged();

                var mode = value switch
                {
                    1 => AppThemeMode.Dark,
                    2 => AppThemeMode.Light,
                    _ => AppThemeMode.System
                };

                App.ApplyTheme(mode);
                SaveCurrentSettings();
            }
        }
    }

    public int SelectedLanguageIndex
    {
        get => _selectedLanguageIndex;
        set
        {
            if (_selectedLanguageIndex != value && value is 0 or 1)
            {
                _selectedLanguageIndex = value;
                OnPropertyChanged();

                var lang = value == 1 ? "en" : "tr";
                ShowRestartNote = !string.Equals(lang, _initialLanguage, StringComparison.OrdinalIgnoreCase);
                SaveCurrentSettings();
            }
        }
    }

    public bool ShowRestartNote
    {
        get => _showRestartNote;
        private set
        {
            if (_showRestartNote != value)
            {
                _showRestartNote = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RestartNoteVisibility));
            }
        }
    }

    public Visibility RestartNoteVisibility => ShowRestartNote ? Visibility.Visible : Visibility.Collapsed;

    public void OpenBackupFolder()
    {
        var path = AppInfo.BackupDirectory;
        OpenFolderSafe(path);
    }

    public void OpenLogsFolder()
    {
        var path = AppInfo.LogsDirectory;
        OpenFolderSafe(path);
    }

    private void SaveCurrentSettings()
    {
        var mode = _selectedThemeIndex switch
        {
            1 => AppThemeMode.Dark,
            2 => AppThemeMode.Light,
            _ => AppThemeMode.System
        };

        var lang = _selectedLanguageIndex == 1 ? "en" : "tr";
        App.SettingsService.Save(new AppSettings(mode, lang, SelectedBackupMode));
    }

    private static void OpenFolderSafe(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
