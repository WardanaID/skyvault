using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;

namespace SkyVault.App.Controls;

public sealed partial class FootageSelectionBar : UserControl
{
    public MainViewModel ViewModel => App.ViewModel;

    public event EventHandler<RoutedEventArgs>? ClearSelectionClicked;
    public event EventHandler<RoutedEventArgs>? UploadSelectedClicked;
    public event EventHandler<RoutedEventArgs>? OffloadSelectedClicked;
    public event EventHandler<RoutedEventArgs>? CopySelectedClicked;
    public event EventHandler<RoutedEventArgs>? FreeUpSpaceClicked;

    public FootageSelectionBar()
    {
        InitializeComponent();
    }

    private void OnClearSelectionButtonClicked(object sender, RoutedEventArgs e) =>
        ClearSelectionClicked?.Invoke(this, e);

    private void OnUploadSelectedButtonClicked(object sender, RoutedEventArgs e) =>
        UploadSelectedClicked?.Invoke(this, e);

    private void OnOffloadSelectedButtonClicked(object sender, RoutedEventArgs e) =>
        OffloadSelectedClicked?.Invoke(this, e);

    private void OnCopySelectedButtonClicked(object sender, RoutedEventArgs e) =>
        CopySelectedClicked?.Invoke(this, e);

    private void OnFreeUpSpaceButtonClicked(object sender, RoutedEventArgs e) =>
        FreeUpSpaceClicked?.Invoke(this, e);
}
