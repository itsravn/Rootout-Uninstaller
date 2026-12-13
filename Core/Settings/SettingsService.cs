using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rootout.Core.Uninstall;

namespace Rootout.Core.Settings;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppThemeMode
{
    System,
    Dark,
    Light
}

public sealed record AppSettings(
    AppThemeMode Theme = AppThemeMode.System,
    string Language = "",
    BackupMode Backup = BackupMode.Smart)
{
    public static string GetDefaultLanguage(CultureInfo? uiCulture = null)
    {
        var culture = uiCulture ?? CultureInfo.CurrentUICulture;
        return string.Equals(culture.TwoLetterISOLanguageName, "tr", StringComparison.OrdinalIgnoreCase)
            ? "tr"
            : "en";
    }

    public static AppSettings CreateDefault(CultureInfo? uiCulture = null)
    {
        return new AppSettings(AppThemeMode.System, GetDefaultLanguage(uiCulture), BackupMode.Smart);
    }

    public AppSettings Normalize(CultureInfo? uiCulture = null)
    {
        var validTheme = Enum.IsDefined(Theme) ? Theme : AppThemeMode.System;
        var normalizedLang = Language?.Trim().ToLowerInvariant() switch
        {
            "tr" => "tr",
            "en" => "en",
            _ => GetDefaultLanguage(uiCulture)
        };

        var validBackup = Enum.IsDefined(Backup) ? Backup : BackupMode.Smart;
        return new AppSettings(validTheme, normalizedLang, validBackup);
    }
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    private readonly string _settingsFilePath;

    public SettingsService(string? settingsFilePath = null)
    {
        _settingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? Path.Combine(AppInfo.DataDirectory, "settings.json")
            : settingsFilePath;
    }

    public string SettingsFilePath => _settingsFilePath;

    public AppSettings Load(CultureInfo? uiCulture = null)
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return AppSettings.CreateDefault(uiCulture);
            }

            var json = File.ReadAllText(_settingsFilePath);
            var parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return parsed is null
                ? AppSettings.CreateDefault(uiCulture)
                : parsed.Normalize(uiCulture);
        }
        catch
        {
            return AppSettings.CreateDefault(uiCulture);
        }
    }

    public void Save(AppSettings settings)
    {
        var normalized = settings.Normalize();
        var dir = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(normalized, JsonOptions);
        File.WriteAllText(_settingsFilePath, json);
    }
}
