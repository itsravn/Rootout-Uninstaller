using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Rootout.ViewModels;

namespace Rootout.Views;

public sealed partial class CleanupPage : Page
{
    public CleanupViewModel ViewModel { get; } = new();

    public CleanupPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = ViewModel.StartScanAllAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.CancelOngoing();
        base.OnNavigatedFrom(e);
    }
}
