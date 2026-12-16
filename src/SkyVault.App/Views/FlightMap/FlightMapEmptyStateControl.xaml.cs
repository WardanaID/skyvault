using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;

namespace SkyVault.App.Views.FlightMap;

public sealed partial class FlightMapEmptyStateControl : UserControl
{
    public MainViewModel ViewModel => App.ViewModel;

    public event RoutedEventHandler? ResetFiltersClicked;
    public event RoutedEventHandler? GoToAccountsClicked;

    public FlightMapEmptyStateControl()
    {
        InitializeComponent();
    }

    public void UpdateState(bool isEmpty, bool isFilteredEmpty, LocalizationService loc)
    {
        Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (!isEmpty) return;

        if (isFilteredEmpty)
        {
            EmptyStateTitleText.Text = loc.FlightMapEmptyFilteredTitle;
            EmptyStateDescText.Text = loc.FlightMapEmptyFilteredDesc;
            EmptyResetFilterBtn.Visibility = Visibility.Visible;
            EmptyGoAccountsBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            EmptyStateTitleText.Text = loc.FlightMapEmptyTitle;
            EmptyStateDescText.Text = loc.FlightMapEmptyDesc;
            EmptyResetFilterBtn.Visibility = Visibility.Collapsed;
            EmptyGoAccountsBtn.Visibility = Visibility.Visible;
        }
    }

    private void OnResetMapFiltersClicked(object sender, RoutedEventArgs e) =>
        ResetFiltersClicked?.Invoke(sender, e);

    private void OnGoToAccountsClicked(object sender, RoutedEventArgs e) =>
        GoToAccountsClicked?.Invoke(sender, e);
}
