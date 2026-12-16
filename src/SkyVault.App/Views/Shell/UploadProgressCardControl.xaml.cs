using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;

namespace SkyVault.App.Views.Shell;

public sealed partial class UploadProgressCardControl : UserControl
{
    public MainViewModel ViewModel => App.ViewModel;

    public event RoutedEventHandler? OpenDiagnosticsLogRequested;
    public event RoutedEventHandler? OpenTransfersRequested;

    public UploadProgressCardControl()
    {
        InitializeComponent();
    }

    private void OnOpenDiagnosticsLogClicked(object sender, RoutedEventArgs e) =>
        OpenDiagnosticsLogRequested?.Invoke(this, e);

    private void OnOpenTransfersClicked(object sender, RoutedEventArgs e) =>
        OpenTransfersRequested?.Invoke(this, e);
}
