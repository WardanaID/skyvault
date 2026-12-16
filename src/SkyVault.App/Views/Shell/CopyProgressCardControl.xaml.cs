using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;

namespace SkyVault.App.Views.Shell;

public sealed partial class CopyProgressCardControl : UserControl
{
    public MainViewModel ViewModel => App.ViewModel;

    public CopyProgressCardControl()
    {
        InitializeComponent();
    }
}
