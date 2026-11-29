using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;
using SkyVault.Core.Models;

namespace SkyVault.App.Views.Dialogs;

public sealed partial class FreeUpSpaceDialog : ContentDialog
{
    private readonly MainViewModel _viewModel;
    private readonly FreeUpSpacePlan _plan;

    public FreeUpSpaceDialog(MainViewModel viewModel, FreeUpSpacePlan plan)
    {
        _viewModel = viewModel;
        _plan = plan;
        InitializeComponent();

        VerifyLiveServerCheck.IsChecked = _viewModel.Settings.VerifyLiveBeforeDelete;

        TotalReclaimHeaderText.Text = $"Ringkasan Penghapusan ({UnifiedFootageItem.FormatBytes(plan.TotalReclaimableBytes)} akan dibebaskan):";
        BreakdownLinesText.Text =
            $"- {plan.VideoAndPhotoCount} Media Utama (.MP4/.MOV/.JPG/.DNG): {UnifiedFootageItem.FormatBytes(plan.PrimaryBytes)}\n" +
            $"- {plan.ProxyCount} File Proxy Lokal (.LRF/.THM): {UnifiedFootageItem.FormatBytes(plan.ProxyBytes)}\n" +
            $"- {plan.SrtCount} File Telemetri (.SRT ter-upload): {UnifiedFootageItem.FormatBytes(plan.SrtBytes)}";

        LockedFilesNoticeText.Text =
            $"PROTEKSI AKTIF: {plan.LockedUnuploadedCount} klip ({UnifiedFootageItem.FormatBytes(plan.LockedUnuploadedBytes)}) yang belum ter-upload dikunci otomatis dan TIDAK AKAN tersentuh.";

        IsPrimaryButtonEnabled = plan.VerifiedCandidates.Count > 0;
    }

    private async void OnConfirmDeleteClicked(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            IsPrimaryButtonEnabled = false;
            DeleteProgressBar.Visibility = Visibility.Visible;
            DeleteStatusText.Visibility = Visibility.Visible;

            var progress = new Progress<(int Current, int Total, string FileName)>(p =>
            {
                DeleteProgressBar.Value = p.Total > 0 ? (p.Current * 100.0) / p.Total : 100;
                DeleteStatusText.Text = $"Membersihkan ({p.Current}/{p.Total}): {p.FileName}";
            });

            bool verifyLive = VerifyLiveServerCheck.IsChecked == true;
            var (deleted, freedBytes, skipped) = await _viewModel.StagingService.ExecuteFreeUpSpaceAsync(
                _plan,
                verifyLive,
                (accId, driveFileId, size, md5, ct) => _viewModel.VerifyCloudFileLiveDualProviderAsync(accId, driveFileId, size, md5, ct),
                progress);

            await _viewModel.ScanAllSourcesAndRebuildTimelineAsync();

            string msg = $"Berhasil mengosongkan {UnifiedFootageItem.FormatBytes(freedBytes)} ({deleted} klip aman dihapus dari kartu memori).";
            if (skipped > 0)
            {
                msg += $" {skipped} file dilewati demi keamanan karena verifikasi server berubah.";
            }
            _viewModel.RaiseToast(msg);
        }
        finally
        {
            deferral.Complete();
        }
    }
}
