using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;

namespace SkyVault.App.Views.Shell;

public sealed partial class PostUpdateChangelogCardControl : UserControl
{
    public MainViewModel ViewModel => App.ViewModel;

    public event RoutedEventHandler? OpenFullChangelogRequested;

    public PostUpdateChangelogCardControl()
    {
        InitializeComponent();
    }

    private void OnViewFullChangelogClicked(object sender, RoutedEventArgs e) =>
        OpenFullChangelogRequested?.Invoke(this, e);
}
