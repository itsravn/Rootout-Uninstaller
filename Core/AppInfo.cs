namespace Rootout.Core;

/// <summary>Uygulama adı ve veri klasörleri. Eski ad (cbaUninstaller) yalnızca veri taşıma ve geriye uyumluluk içindir.</summary>
public static class AppInfo
{
    public const string Name = "Rootout";

    /// <summary>Uygulamanın önceki adı: %LOCALAPPDATA%\cbaUninstaller altındaki ayar/yedek/günlükler taşınır.</summary>
    public const string LegacyName = "cbaUninstaller";

    public static string DataDirectory => Path.Combine(LocalAppData, Name);

    public static string LegacyDataDirectory => Path.Combine(LocalAppData, LegacyName);

    public static string BackupDirectory => Path.Combine(DataDirectory, "backup");

    public static string LegacyBackupDirectory => Path.Combine(LegacyDataDirectory, "backup");

    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
}
