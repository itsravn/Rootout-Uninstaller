using Microsoft.UI.Xaml;
using Rootout.Core;
using Rootout.Core.Localization;
using Rootout.Core.Settings;
using Rootout.Core.Uninstall;

namespace Rootout;

public partial class App : Application
{
    private static readonly SettingsService SettingsStore = new();
    private MainWindow? _window;

    public App()
    {
        // Yönetici yardımcı süreci: ayar okuma ve veri taşıma YAPILMAZ (yükseltilmiş süreç kullanıcının
        // klasörlerinde dosya taşımamalı; başka bir yönetici hesabıyla açıldıysa AppData da o hesabındır).
        if (ElevationService.IsElevatedJobInvocation(Environment.GetCommandLineArgs()))
        {
            // Yalnızca dil okunur (onay penceresi için); ayar dosyasına yazılmaz.
            LocalizationService.CurrentLanguage = SettingsStore.Load().Language;
            InitializeComponent();
            return;
        }

        // Ad değişikliği (cbaUninstaller → Rootout): eski ayar, yedek ve günlükleri bir kez yeni klasöre taşı.
        // SettingsStore statik olduğu için okunmadan önce taşınmalı; taşıma başarısız olursa varsayılanlarla devam edilir.
        LegacyDataMigrator.Migrate();
        var settings = SettingsStore.Load();
        LocalizationService.CurrentLanguage = settings.Language;
        CurrentSettings = settings;

        InitializeComponent();
    }

    public static AppSettings CurrentSettings { get; private set; } = AppSettings.CreateDefault();

    public static SettingsService SettingsService => SettingsStore;

    public static void ApplyTheme(AppThemeMode mode)
    {
        CurrentSettings = CurrentSettings with { Theme = mode };
        if (Current is App app && app._window is not null)
        {
            app._window.ApplyTheme(mode);
        }
    }

    public static void SetBackupMode(BackupMode mode)
    {
        CurrentSettings = CurrentSettings with { Backup = mode };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // "Yönetici izniyle sil": aynı EXE runas ile, iş dosyası parametresiyle başlatılır. Bu modda pencere
        // açılmaz; iş yürütülür, sonuç dosyaya yazılır ve süreç kapanır.
        var commandLine = Environment.GetCommandLineArgs();
        if (ElevationService.IsElevatedJobInvocation(commandLine))
        {
            Environment.Exit(ElevationService.RunJobFile(commandLine, Views.ElevationConfirmDialog.Confirm));
            return;
        }

        _window = new MainWindow();
        _window.ApplyTheme(CurrentSettings.Theme);
        _window.Activate();
    }
}
