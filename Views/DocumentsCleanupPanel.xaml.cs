using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Rootout.ViewModels;

namespace Rootout.Views;

/// <summary>Temizlik sayfasındaki "Belgeler ve oyun klasörleri" bölümü. İş mantığı DocumentsCleanupViewModel / Core'da.</summary>
public sealed partial class DocumentsCleanupPanel : UserControl
{
    public DocumentsCleanupViewModel ViewModel { get; } = new();

    public DocumentsCleanupPanel()
    {
        InitializeComponent();
        Unloaded += (_, _) => ViewModel.Cancel();
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.ScanAsync();
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.DeleteSelectedAsync();
    }
}
