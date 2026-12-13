using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Rootout.Core.Localization;
using Rootout.ViewModels;

namespace Rootout.Views;

public sealed partial class RestorePage : Page
{
    public RestoreViewModel ViewModel { get; } = new();

    public RestorePage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = ViewModel.LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.CancelOngoing();
        base.OnNavigatedFrom(e);
    }

    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BackupItemViewModel item })
        {
            await ViewModel.RestoreItemAsync(item);
        }
    }

    private async void DeleteBackupButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BackupItemViewModel item })
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = LocalizationService.Get("Restore.DeleteConfirmTitle"),
            Content = LocalizationService.Get("Restore.DeleteConfirmBody"),
            PrimaryButtonText = LocalizationService.Get("Restore.DeleteConfirmPrimary"),
            CloseButtonText = LocalizationService.Get("Programs.Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            await ViewModel.DeleteItemAsync(item);
        }
    }
}
