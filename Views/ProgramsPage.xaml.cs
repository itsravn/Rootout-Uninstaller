using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;
using Rootout.Core.Localization;
using Rootout.Core.Programs;
using Rootout.Core.Uninstall;
using Rootout.ViewModels;

namespace Rootout.Views;

public sealed partial class ProgramsPage : Page
{
    public ProgramsViewModel ViewModel { get; } = new();

    public ProgramsPage()
    {
        InitializeComponent();
        DataContext = ViewModel;

        // Kalıntı paneli artık saydam (Mica) bir katman; açıkken alttaki liste gizlenir.
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ProgramsViewModel.LeftoverPanelVisibility))
            {
                UpdateMainContentVisibility();
            }
            else if (args.PropertyName == nameof(ProgramsViewModel.DriveOptions))
            {
                RebuildDriveSelector();
            }
            else if (args.PropertyName == nameof(ProgramsViewModel.SelectedDriveIndex))
            {
                SyncDriveSelection();
            }
        };
        UpdateMainContentVisibility();
    }

    private bool _syncingDriveSelector;

    private void RebuildDriveSelector()
    {
        DriveChipsPanel.Children.Clear();
        for (var i = 0; i < ViewModel.DriveOptions.Count; i++)
        {
            DriveChipsPanel.Children.Add(CreateDriveChip(ViewModel.DriveOptions[i], i));
        }

        SyncDriveSelection();
    }

    /// <summary>Disk seçeneği için hap şeklinde, kenarlıklı ve üzerine gelince vurgulanan bir düğme.</summary>
    private ToggleButton CreateDriveChip(DriveFilterOption option, int index)
    {
        var countBadge = new TextBlock
        {
            Text = option.Count.ToString(LocalizationService.GetCulture()),
            FontSize = 12,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new FontIcon { Glyph = option.Root is null ? "\uE71D" : "\uEDA2", FontSize = 14 });
        content.Children.Add(new TextBlock { Text = option.Label, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(countBadge);

        var chip = new ToggleButton
        {
            Content = content,
            Tag = index,
            Padding = new Thickness(14, 6, 10, 6),
            MinHeight = 34,
            CornerRadius = new CornerRadius(17)
        };
        chip.Click += DriveChip_Click;
        return chip;
    }

    private void SyncDriveSelection()
    {
        _syncingDriveSelector = true;
        try
        {
            for (var i = 0; i < DriveChipsPanel.Children.Count; i++)
            {
                if (DriveChipsPanel.Children[i] is ToggleButton chip)
                {
                    chip.IsChecked = i == ViewModel.SelectedDriveIndex;
                }
            }
        }
        finally
        {
            _syncingDriveSelector = false;
        }
    }

    private void DriveChip_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingDriveSelector || sender is not ToggleButton { Tag: int index })
        {
            return;
        }

        ViewModel.SelectedDriveIndex = index;
        // Seçili olana tekrar tıklanırsa da dolu kalsın (radyo düğmesi davranışı).
        SyncDriveSelection();
    }

    private void ResetFilters_Click(object sender, RoutedEventArgs e) => ViewModel.ResetFilters();

    private void ProgramsListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is ProgramItemViewModel item)
        {
            item.EnsureIconLoaded();
        }
    }

    private void UpdateMainContentVisibility()
    {
        MainContent.Visibility = ViewModel.LeftoverPanelVisibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = ViewModel.LoadAsync(forceRefresh: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.CancelOngoing();
        base.OnNavigatedFrom(e);
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.LoadAsync(forceRefresh: true);
    }

    private void SortByName_Click(object sender, RoutedEventArgs e) => ViewModel.SortByColumn(ProgramSortColumn.Name);
    private void SortBySize_Click(object sender, RoutedEventArgs e) => ViewModel.SortByColumn(ProgramSortColumn.Size);
    private void SortByInstallDate_Click(object sender, RoutedEventArgs e) => ViewModel.SortByColumn(ProgramSortColumn.InstallDate);
    private void SortByLastUsed_Click(object sender, RoutedEventArgs e) => ViewModel.SortByColumn(ProgramSortColumn.LastUsed);

    private async void UninstallButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.SelectedProgram?.Model;
        if (selected is null)
        {
            return;
        }

        var confirmDialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = LocalizationService.Get("Programs.ConfirmUninstallTitle"),
            Content = LocalizationService.Format("Programs.ConfirmUninstallBody", selected.DisplayName),
            PrimaryButtonText = LocalizationService.Get("Programs.UninstallButton"),
            CloseButtonText = LocalizationService.Get("Programs.Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        var confirmResult = await confirmDialog.ShowAsync();
        if (confirmResult != ContentDialogResult.Primary)
        {
            return;
        }

        var runResult = await ViewModel.RunSelectedUninstallAsync();

        if (runResult.Status == UninstallRunStatus.UninstallerMissing)
        {
            // Kaldırıcı yok/bozuk: zorla kaldırmayı öner.
            var offer = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Title = LocalizationService.Get("Forced.OfferTitle"),
                Content = CreateDialogText(LocalizationService.Format("Forced.OfferBody", selected.DisplayName)),
                PrimaryButtonText = LocalizationService.Get("Forced.Button"),
                CloseButtonText = LocalizationService.Get("Programs.Cancel"),
                DefaultButton = ContentDialogButton.Close
            };

            if (await offer.ShowAsync() == ContentDialogResult.Primary)
            {
                await ConfirmAndForceUninstallAsync(selected);
            }

            return;
        }

        if (runResult.Status == UninstallRunStatus.Cancelled || runResult.Status == UninstallRunStatus.Failed)
        {
            return;
        }

        if (runResult.Status == UninstallRunStatus.StillInstalled)
        {
            var stillDialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Title = LocalizationService.Get("Programs.StillInstalledTitle"),
                Content = LocalizationService.Get("Programs.StillInstalledBody"),
                PrimaryButtonText = LocalizationService.Get("Programs.ScanLeftovers"),
                CloseButtonText = LocalizationService.Get("Programs.Cancel"),
                DefaultButton = ContentDialogButton.Close
            };

            var stillResult = await stillDialog.ShowAsync();
            if (stillResult != ContentDialogResult.Primary)
            {
                await ViewModel.LoadAsync(forceRefresh: true);
                return;
            }
        }

        await ViewModel.OpenLeftoversAndScanAsync(selected);
    }

    private async void ForceUninstallButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.SelectedProgram?.Model;
        if (selected is not null)
        {
            await ConfirmAndForceUninstallAsync(selected);
        }
    }

    private async Task ConfirmAndForceUninstallAsync(InstalledProgram program)
    {
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = LocalizationService.Format("Forced.ConfirmTitle", program.DisplayName),
            Content = CreateDialogText(LocalizationService.Format(
                "Forced.ConfirmBody",
                program.DisplayName,
                ProgramsViewModel.GetBackupModeText(App.CurrentSettings.Backup))),
            PrimaryButtonText = LocalizationService.Get("Forced.ConfirmButton"),
            CloseButtonText = LocalizationService.Get("Programs.Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        // Burada hiçbir şey silinmez: silinecekler kalıntı panelinde listelenir, kullanıcı seçip "Seçilenleri sil" der.
        await ViewModel.OpenForcedUninstallAsync(program);
    }

    private async void BatchUninstall_Click(object sender, RoutedEventArgs e)
    {
        var programs = ViewModel.GetCheckedPrograms();
        if (programs.Count == 0)
        {
            return;
        }

        const int maxListed = 12;
        var list = string.Join("\n", programs.Take(maxListed).Select(p => $"• {p.DisplayName}"));
        if (programs.Count > maxListed)
        {
            list += "\n" + LocalizationService.Format("Batch.ConfirmMore", programs.Count - maxListed);
        }

        var body = LocalizationService.Get(ViewModel.PreferSilent ? "Batch.ConfirmBodySilent" : "Batch.ConfirmBodyNormal");
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = LocalizationService.Format("Batch.ConfirmTitle", programs.Count),
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                Content = CreateDialogText($"{body}\n\n{list}")
            },
            PrimaryButtonText = LocalizationService.Get("Programs.UninstallButton"),
            CloseButtonText = LocalizationService.Get("Programs.Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        await ViewModel.RunBatchUninstallAsync();
    }

    private void SelectVisible_Click(object sender, RoutedEventArgs e) => ViewModel.SelectAllVisible();

    private void ClearChecked_Click(object sender, RoutedEventArgs e) => ViewModel.ClearChecked();

    private void StopBatch_Click(object sender, RoutedEventArgs e) => ViewModel.RequestStopBatch();

    private async void ElevateLeftoversButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RetryWithElevationAsync();
    }

    private static TextBlock CreateDialogText(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 460
    };

    private async void DeleteLeftoversButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.DeleteSelectedLeftoversAsync();
    }

    private async void SkipLeftoversButton_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.CloseLeftoverPanelAsync(refreshList: true);
    }
}
