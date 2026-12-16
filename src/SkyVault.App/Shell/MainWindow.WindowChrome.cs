using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Services;
using SkyVault.Core.Services;
using WinRT.Interop;

namespace SkyVault.App;

public sealed partial class MainWindow
{
    private bool _closeWarningDialogOpen;

    public void ApplyDisplayScaling(int uiScalePercent, int textScalePercent)
    {
        UiScalingService.Instance.UpdateScale(uiScalePercent, textScalePercent);
        UiScaleHost.ScaleFactor = UiScalingService.Instance.UiScaleFactor;
        UpdateTitleBarMetricsForScale();

        UiScalingService.Instance.ApplyTextScaleToSubtree(RootGrid);

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            UpdateTitleBarMetricsForScale();
            try
            {
                SetTitleBar(TitleBarDragRegion);
            }
            catch
            {
            }

            if (UiScalingService.Instance.ShouldApplyTextScale)
            {
                UiScalingService.Instance.ApplyTextScaleToSubtree(RootGrid);
            }
        });
    }

    private void UpdateTitleBarMetricsForScale()
    {
        double rightInsetDips = 0.0;
        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported() && RootGrid.XamlRoot is { RasterizationScale: > 0 } xamlRoot)
            {
                rightInsetDips = AppWindow.TitleBar.RightInset / xamlRoot.RasterizationScale;
            }
        }
        catch
        {
        }

        double logicalRightPad = UiScalingPolicy.ComputeTitleBarRightPadding(
            rightInsetDips,
            UiScalingService.Instance.UiScalePercent);
        AppTitleBar.Padding = new Thickness(16, 0, logicalRightPad, 0);
    }

    private void TryApplyMicaBackdrop()
    {
        if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        }
        else if (Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported())
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (App.IsExplicitExitRequested)
        {
            (Application.Current as App)?.CleanupServices();
            return;
        }

        // Prevent accidental close while uploads are actively running!
        if (ViewModel.HasActiveTransfers)
        {
            args.Cancel = true;
            if (_closeWarningDialogOpen || RootGrid.XamlRoot is null) return;

            _closeWarningDialogOpen = true;
            try
            {
                int remaining = ViewModel.RunningAndQueuedJobs.Count;
                var warnDialog = new Views.Dialogs.CloseTransferWarningDialog(
                    remaining,
                    ViewModel.OverallQueueSummary,
                    ViewModel.CopyWidgetHeaderText)
                {
                    XamlRoot = RootGrid.XamlRoot,
                    RequestedTheme = RootGrid.ActualTheme
                };
                UiScalingService.Instance.ApplyToDialog(warnDialog);

                await warnDialog.ShowAsync();
                if (warnDialog.SelectedAction == Views.Dialogs.CloseTransferWarningAction.HideToTray)
                {
                    sender.Hide();
                    ViewModel.TrayService.ShowNotification(
                        ViewModel.Loc["TrayRunningTitle"],
                        ViewModel.Loc["TrayRunningBody"]);
                }
                else if (warnDialog.SelectedAction == Views.Dialogs.CloseTransferWarningAction.StopAndExit)
                {
                    ViewModel.StopAllTransfersForExit();
                    App.IsExplicitExitRequested = true;
                    (Application.Current as App)?.CleanupServices();
                    Close();
                    Application.Current.Exit();
                }
            }
            finally
            {
                _closeWarningDialogOpen = false;
            }
            return;
        }

        (Application.Current as App)?.CleanupServices();
    }

    public void RestoreFromTray()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }

        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        if (hwnd != IntPtr.Zero)
        {
            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SwRestore);
            }
            SetForegroundWindow(hwnd);
        }

        Activate();
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
