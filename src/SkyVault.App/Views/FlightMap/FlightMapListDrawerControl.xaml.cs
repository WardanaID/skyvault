using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SkyVault.App.ViewModels;
using SkyVault.Core.Models;

namespace SkyVault.App.Views.FlightMap;

public sealed partial class FlightMapListDrawerControl : UserControl
{
    public MainViewModel ViewModel => App.ViewModel;

    public event RoutedEventHandler? CloseRequested;
    public event PointerEventHandler? ItemPointerEntered;
    public event PointerEventHandler? ItemPointerExited;
    public event TappedEventHandler? ItemTapped;
    public event DoubleTappedEventHandler? ItemDoubleTapped;

    public FlightMapListDrawerControl()
    {
        InitializeComponent();
    }

    public void SetItems(IList<UnifiedFootageItem> items)
    {
        FlightListView.ItemsSource = items;
        DrawerFlightCountText.Text = items.Count.ToString(CultureInfo.InvariantCulture);
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(sender, e);

    private void OnDrawerItemPointerEntered(object sender, PointerRoutedEventArgs e) =>
        ItemPointerEntered?.Invoke(sender, e);

    private void OnDrawerItemPointerExited(object sender, PointerRoutedEventArgs e) =>
        ItemPointerExited?.Invoke(sender, e);

    private void OnDrawerItemTapped(object sender, TappedRoutedEventArgs e) =>
        ItemTapped?.Invoke(sender, e);

    private void OnDrawerItemDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        ItemDoubleTapped?.Invoke(sender, e);
}
