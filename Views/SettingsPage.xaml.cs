using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Rootout.ViewModels;

namespace Rootout.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; } = new();

    public SettingsPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    private void OpenBackupFolder_Click(object sender, RoutedEventArgs e) => ViewModel.OpenBackupFolder();
    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e) => ViewModel.OpenLogsFolder();
}
