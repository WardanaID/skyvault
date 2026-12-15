using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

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

        var loc = LocalizationService.Instance;
        Title = loc["FreeUpTitle"];
        PrimaryButtonText = loc["FreeUpConfirm"];
        CloseButtonText = loc.Cancel;
        SafeNoticeText.Text = loc["FreeUpSafeNotice"];
        VerifyLiveServerNoticeText.Text = loc["FreeUpVerifyLiveCheck"];

        TotalReclaimHeaderText.Text = loc.Format("FreeUpSummaryHeaderFormat", UnifiedFootageItem.FormatBytes(plan.TotalReclaimableBytes));
        BreakdownLinesText.Text = loc.Format(
            "FreeUpBreakdownFormat",
            plan.VideoAndPhotoCount,
            UnifiedFootageItem.FormatBytes(plan.PrimaryBytes),
            plan.ProxyCount,
            UnifiedFootageItem.FormatBytes(plan.ProxyBytes),
            plan.SrtCount,
            UnifiedFootageItem.FormatBytes(plan.SrtBytes));

        LockedFilesNoticeText.Text = loc.Format(
            "FreeUpProtectionNoticeFormat",
            plan.LockedUnuploadedCount,
            UnifiedFootageItem.FormatBytes(plan.LockedUnuploadedBytes));

        IsPrimaryButtonEnabled = plan.VerifiedCandidates.Count > 0;
    }

    private async void OnConfirmDeleteClicked(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        var loc = LocalizationService.Instance;
        try
        {
            IsPrimaryButtonEnabled = false;
            DeleteProgressBar.Visibility = Visibility.Visible;
            DeleteStatusText.Visibility = Visibility.Visible;

            var progress = new Progress<(int Current, int Total, string FileName)>(p =>
            {
                DeleteProgressBar.Value = p.Total > 0 ? (p.Current * 100.0) / p.Total : 100;
                DeleteStatusText.Text = loc.Format("FreeUpCleaningProgressFormat", p.Current, p.Total, p.FileName);
            });

            var (deleted, freedBytes, skipped) = await Task.Run(() => _viewModel.StagingService.ExecuteFreeUpSpaceAsync(
                _plan,
                (accId, driveFileId, size, md5, ct) => _viewModel.VerifyCloudFileLiveDualProviderAsync(accId, driveFileId, size, md5, ct),
                progress,
                dispatchToUi: _viewModel.RunOnUi));

            await _viewModel.ScanAllSourcesAndRebuildTimelineAsync();

            string msg = loc.Format("FreeUpDoneToastFormat", UnifiedFootageItem.FormatBytes(freedBytes), deleted);
            if (skipped > 0)
            {
                msg += loc.Format("FreeUpSkippedSuffixFormat", skipped);
            }
            _viewModel.RaiseToast(msg);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogError("FreeUpSpace", $"Gagal membersihkan memori: {ex.Message}", ex: ex);
            try
            {
                await _viewModel.ScanAllSourcesAndRebuildTimelineAsync();
            }
            catch
            {
            }
            _viewModel.RaiseToast(loc.Format("FreeUpErrorToastFormat", ex.Message));
        }
        finally
        {
            deferral.Complete();
        }
    }
}
