using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using Windows.UI;
using Rootout.Core.Localization;
using Rootout.Core.Settings;
using Rootout.Views;

namespace Rootout;

public sealed partial class MainWindow : Window
{
    private const int DefaultWindowWidth = 1200;
    private const int DefaultWindowHeight = 720;
    private const int MinimumWindowWidth = 1000;
    private const int MinimumWindowHeight = 650;

    public MainWindow()
    {
        InitializeComponent();

        ApplyNavigationLabels();
        ConfigureWindow();
        ConfigureTitleBar();

        NavView.SelectedItem = ProgramsNavItem;
    }

    public void ApplyTheme(AppThemeMode mode)
    {
        RootGrid.RequestedTheme = mode switch
        {
            AppThemeMode.Dark => ElementTheme.Dark,
            AppThemeMode.Light => ElementTheme.Light,
            _ => ElementTheme.Default
        };

        UpdateTitleBarColors();
    }

    private void ApplyNavigationLabels()
    {
        ProgramsNavItem.Content = LocalizationService.Get("Nav.Programs");
        CleanupNavItem.Content = LocalizationService.Get("Nav.Cleanup");
        RestoreNavItem.Content = LocalizationService.Get("Nav.Restore");
        SettingsNavItem.Content = LocalizationService.Get("Nav.Settings");
    }

    private void ConfigureWindow()
    {
        AppWindow.Title = "Rootout";
        // Görev çubuğu ve Alt+Tab simgesi: çalışma dizininden bağımsız, tam yol ile.
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }
        AppWindow.Resize(new SizeInt32(DefaultWindowWidth, DefaultWindowHeight));

        var version = typeof(MainWindow).Assembly.GetName().Version;
        TitleBarVersionText.Text = version is null ? string.Empty : $"v{version.Major}.{version.Minor}.{version.Build}";

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = MinimumWindowWidth;
            presenter.PreferredMinimumHeight = MinimumWindowHeight;
        }
    }

    private void ConfigureTitleBar()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            // Pencere düğmelerini 48 px yüksekliğindeki özel başlık çubuğuyla hizala.
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }

        UpdateTitleBarColors();
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateTitleBarColors();
    }

    private void UpdateTitleBarColors()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var themeKey = RootGrid.ActualTheme == ElementTheme.Light ? "Light" : "Dark";
        var themeDict = FindThemeDictionary(themeKey);
        if (themeDict is null)
        {
            return;
        }

        var titleBar = AppWindow.TitleBar;
        var transparent = (Color)themeDict["TransparentColor"];
        var primaryText = (Color)themeDict["PrimaryTextColor"];
        var secondaryText = (Color)themeDict["SecondaryTextColor"];
        var hoverBackground = (Color)themeDict["SidebarItemHoverColor"];
        var pressedBackground = (Color)themeDict["SubtleFillColor"];

        titleBar.ButtonBackgroundColor = transparent;
        titleBar.ButtonInactiveBackgroundColor = transparent;
        titleBar.ButtonForegroundColor = primaryText;
        titleBar.ButtonInactiveForegroundColor = secondaryText;
        titleBar.ButtonHoverBackgroundColor = hoverBackground;
        titleBar.ButtonHoverForegroundColor = primaryText;
        titleBar.ButtonPressedBackgroundColor = pressedBackground;
        titleBar.ButtonPressedForegroundColor = primaryText;
    }

    private static ResourceDictionary? FindThemeDictionary(string themeKey)
    {
        foreach (var merged in Application.Current.Resources.MergedDictionaries)
        {
            if (merged.ThemeDictionaries.TryGetValue(themeKey, out var dictObj) &&
                dictObj is ResourceDictionary dict &&
                dict.ContainsKey("PrimaryTextColor"))
            {
                return dict;
            }
        }

        return null;
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item)
        {
            return;
        }

        var pageType = item.Tag switch
        {
            "programs" => typeof(ProgramsPage),
            "cleanup" => typeof(CleanupPage),
            "restore" => typeof(RestorePage),
            "settings" => typeof(SettingsPage),
            _ => null
        };

        if (pageType is not null && ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType, null, new EntranceNavigationTransitionInfo());
        }
    }
}
