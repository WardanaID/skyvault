using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.Core.Localization;
using SkyVault.Core.Services;
using Windows.ApplicationModel.DataTransfer;

namespace SkyVault.App.Views.Dialogs;

public sealed partial class DiagnosticsLogDialog : ContentDialog
{
    private string? _filterFileName;
    private readonly bool _initialized;

    public DiagnosticsLogDialog(string? filterFileName = null)
    {
        _filterFileName = filterFileName;
        InitializeComponent();

        var loc = LocalizationService.Instance;
        Title = loc["DiagDlgTitle"];
        PrimaryButtonText = loc["DiagDlgCopyAllPrimary"];
        SecondaryButtonText = loc["DiagDlgOpenFolderSecondary"];
        CloseButtonText = loc.Close;
        DiagDescText.Text = loc["DiagDlgDesc"];
        ErrorsOnlyCheck.Content = loc["DiagDlgErrorsOnlyCheck"];
        RefreshBtnText.Text = loc.Refresh;
        ClearSessionBtnText.Text = loc["DiagDlgClearSessionBtn"];
        ShowAllFilesLinkBtn.Content = loc["DiagDlgShowAllFilesLink"];
        CopiedFeedbackText.Text = loc["DiagDlgCopiedToast"];

        _initialized = true;
        RefreshLogView();
    }

    private void RefreshLogView()
    {
        if (!_initialized) return;

        if (!string.IsNullOrWhiteSpace(_filterFileName))
        {
            FileFilterBanner.Visibility = Visibility.Visible;
            FileFilterLabel.Text = LocalizationService.Instance.Format("DiagDlgActiveFilterFormat", _filterFileName);
        }
        else
        {
            FileFilterBanner.Visibility = Visibility.Collapsed;
        }

        bool errorsOnly = ErrorsOnlyCheck.IsChecked == true;
        LogOutputBox.Text = AppDiagnosticsLogger.BuildCopyableReport(errorsOnly, _filterFileName);
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e) => RefreshLogView();

    private void OnRefreshClicked(object sender, RoutedEventArgs e) => RefreshLogView();

    private void OnResetFileFilterClicked(object sender, RoutedEventArgs e)
    {
        _filterFileName = null;
        RefreshLogView();
    }

    private void OnClearClicked(object sender, RoutedEventArgs e)
    {
        AppDiagnosticsLogger.ClearInMemory();
        RefreshLogView();
    }

    private void OnCopyAllClicked(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var pkg = new DataPackage();
        pkg.SetText(LogOutputBox.Text);
        Clipboard.SetContent(pkg);
        Clipboard.Flush();

        App.ViewModel?.RaiseToast(LocalizationService.Instance["DiagDlgCopiedToast"]);
    }

    private void OnOpenLogFolderClicked(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        try
        {
            string logPath = AppDiagnosticsLogger.LogFilePath;
            string? dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                Helpers.NativeFileDialogs.OpenFolderInExplorerOffThread(dir, logPath);
            }
        }
        catch
        {
        }
    }
}
