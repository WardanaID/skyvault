using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using SkyVault.Core.Localization;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    // Floating Always-On-Top Bottom-Right Upload Progress Card state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandedUploadCardVisibility))]
    [NotifyPropertyChangedFor(nameof(MinimizedUploadPillVisibility))]
    private bool _isUploadWidgetVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandedUploadCardVisibility))]
    [NotifyPropertyChangedFor(nameof(MinimizedUploadPillVisibility))]
    private bool _isUploadWidgetMinimized;

    public Visibility ExpandedUploadCardVisibility =>
        (IsUploadWidgetVisible && !IsUploadWidgetMinimized) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility MinimizedUploadPillVisibility =>
        (IsUploadWidgetVisible && IsUploadWidgetMinimized) ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    private string _uploadWidgetHeaderText = LocalizationService.Instance["UploadWidgetDefaultHeader"];

    [ObservableProperty]
    private string _currentUploadingFileName = "--";

    [ObservableProperty]
    private string _currentUploadingPercentText = "0%";

    [ObservableProperty]
    private string _currentUploadingStageText = LocalizationService.Instance["UploadWidgetWaiting"];

    [ObservableProperty]
    private string _currentUploadingBytesText = "0 B / 0 B";

    [ObservableProperty]
    private string _currentUploadingElapsedText = "00:00";

    [ObservableProperty]
    private string _currentUploadingFileDetail = string.Empty;

    [ObservableProperty]
    private double _currentUploadingFileProgress;

    [ObservableProperty]
    private bool _isCurrentFileIndeterminate;

    [RelayCommand]
    public void ToggleUploadWidgetMinimize()
    {
        IsUploadWidgetMinimized = !IsUploadWidgetMinimized;
    }

    [RelayCommand]
    public void DismissUploadWidget()
    {
        if (HasActiveTransfers)
        {
            IsUploadWidgetMinimized = true;
        }
        else
        {
            IsUploadWidgetVisible = false;
        }
    }
}
