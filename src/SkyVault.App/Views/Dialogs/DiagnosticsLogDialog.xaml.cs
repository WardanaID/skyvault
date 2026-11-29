using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.Core.Services;
using Windows.ApplicationModel.DataTransfer;

namespace SkyVault.App.Views.Dialogs;

public sealed partial class DiagnosticsLogDialog : ContentDialog
{
    private string? _filterFileName;
    private bool _initialized;

    public DiagnosticsLogDialog(string? filterFileName = null)
    {
        _filterFileName = filterFileName;
        InitializeComponent();
        _initialized = true;
        RefreshLogView();
    }

    private void RefreshLogView()
    {
        if (!_initialized) return;

        if (!string.IsNullOrWhiteSpace(_filterFileName))
        {
            FileFilterBanner.Visibility = Visibility.Visible;
            FileFilterLabel.Text = $"Filter aktif: {_filterFileName}";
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
        // Keep dialog open briefly or copy and close? Let's copy to clipboard AND show toast!
        var pkg = new DataPackage();
        pkg.SetText(LogOutputBox.Text);
        Clipboard.SetContent(pkg);
        Clipboard.Flush();

        App.ViewModel?.RaiseToast("Log diagnostik lengkap berhasil disalin ke Clipboard (siap Ctrl+V).");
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
            }

            if (File.Exists(logPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{logPath}\"",
                    UseShellExecute = true
                });
            }
            else if (!string.IsNullOrWhiteSpace(dir))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
        }
    }
}
