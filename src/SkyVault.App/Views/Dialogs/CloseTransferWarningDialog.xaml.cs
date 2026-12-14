using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.Controls;
using SkyVault.Core.Localization;

namespace SkyVault.App.Views.Dialogs;

public enum CloseTransferWarningAction
{
    StayInApp,
    HideToTray,
    StopAndExit
}

public sealed partial class CloseTransferWarningDialog : ContentDialog
{
    public CloseTransferWarningAction SelectedAction { get; private set; } = CloseTransferWarningAction.StayInApp;

    public CloseTransferWarningDialog(int remainingUploadCount, string uploadQueueSummary, string copyWidgetHeader)
    {
        InitializeComponent();

        var loc = LocalizationService.Instance;
        DialogTitleText.Text = loc["CloseWarnTitle"];

        if (remainingUploadCount > 0)
        {
            TransferStatusIcon.Symbol = VaultSymbol.ArrowUpload;
            TransferStatusText.Text = loc.Format("CloseWarnUploadStatusFormat", remainingUploadCount, uploadQueueSummary);
            ConsequenceWarningText.Text = loc["CloseWarnUploadConsequence"];
        }
        else
        {
            TransferStatusIcon.Symbol = VaultSymbol.Copy;
            TransferStatusText.Text = loc.Format("CloseWarnCopyStatusFormat", copyWidgetHeader);
            ConsequenceWarningText.Text = loc["CloseWarnCopyConsequence"];
        }

        HideToTrayBtnText.Text = loc["CloseWarnBtnTray"];
        StopAndExitBtnText.Text = loc["CloseWarnBtnExit"];
        StayInAppBtnText.Text = loc["CloseWarnBtnStay"];
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        HideToTrayBtn.Focus(FocusState.Programmatic);
    }

    private void OnHideToTrayClicked(object sender, RoutedEventArgs e)
    {
        SelectedAction = CloseTransferWarningAction.HideToTray;
        Hide();
    }

    private void OnStopAndExitClicked(object sender, RoutedEventArgs e)
    {
        SelectedAction = CloseTransferWarningAction.StopAndExit;
        Hide();
    }

    private void OnStayInAppClicked(object sender, RoutedEventArgs e)
    {
        SelectedAction = CloseTransferWarningAction.StayInApp;
        Hide();
    }
}
