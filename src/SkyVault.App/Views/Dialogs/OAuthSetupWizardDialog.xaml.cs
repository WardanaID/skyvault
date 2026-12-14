using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.Helpers;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;
using SkyVault.Core.Services;
using Windows.ApplicationModel.DataTransfer;
using WinRT.Interop;

namespace SkyVault.App.Views.Dialogs;

public sealed partial class OAuthSetupWizardDialog : ContentDialog
{
    private readonly MainViewModel _viewModel;
    private readonly bool[] _stepDone = new bool[5];
    private CancellationTokenSource? _loginCts;
    private string? _pendingRecoveryUrl;

    public OAuthSetupWizardDialog(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();

        var loc = LocalizationService.Instance;
        Title = loc["OAuthDlgTitle"];
        PrimaryButtonText = loc["OAuthDlgPrimaryBtn"];
        CloseButtonText = loc.Close;

        TipBannerText.Text = loc["OAuthDlgTipBanner"];
        AlreadyReadyTitleText.Text = loc["OAuthDlgAlreadyReadyTitle"];
        AlreadyReadyDescText.Text = loc["OAuthDlgAlreadyReadyDesc"];
        OpenTestUsersQuickBtnText.Text = loc["OAuthDlgOpenTestUsersQuickBtn"];
        GuideExpanderHeaderText.Text = loc["OAuthDlgGuideExpanderHeader"];
        ReqHeaderText.Text = loc["OAuthDlgReqHeader"];

        Step1TitleText.Text = loc["OAuthDlgStep1Title"];
        Step1DescText.Text = loc["OAuthDlgStep1Desc"];
        Step1BtnText.Text = loc["OAuthDlgStep1Btn"];

        Step2TitleText.Text = loc["OAuthDlgStep2Title"];
        Step2DescText.Text = loc["OAuthDlgStep2Desc"];
        Step2BtnText.Text = loc["OAuthDlgStep2Btn"];

        Step3TitleText.Text = loc["OAuthDlgStep3Title"];
        Step3DescText.Text = loc["OAuthDlgStep3Desc"];
        Step3OverviewBtnText.Text = loc["OAuthDlgStep3OverviewBtn"];
        Step3AudienceBtnText.Text = loc["OAuthDlgStep3AudienceBtn"];

        Step4TitleText.Text = loc["OAuthDlgStep4Title"];
        Step4DescText.Text = loc["OAuthDlgStep4Desc"];
        Step4BtnText.Text = loc["OAuthDlgStep4Btn"];

        Step5TitleText.Text = loc["OAuthDlgStep5Title"];
        BrowserNoteTitleText.Text = loc["OAuthDlgBrowserNoteTitle"];
        BrowserNoteBodyText.Text = loc["OAuthDlgBrowserNoteBody"];
        DpapiNoticeText.Text = loc["OAuthDlgDpapiNotice"];
        ConnectingStatusText.Text = loc["OAuthDlgConnectingStatus"];
        CancelLoginBtnText.Text = loc["OAuthDlgCancelLoginBtn"];

        bool alreadyConfigured = _viewModel.AuthService.HasConfiguredCredentials();
        if (alreadyConfigured)
        {
            for (int i = 0; i < _stepDone.Length; i++)
            {
                _stepDone[i] = true;
            }
            FirstTimeBanner.Visibility = Visibility.Collapsed;
            AlreadyConfiguredBanner.Visibility = Visibility.Visible;
            SetupStepsExpander.IsExpanded = false;
            ApplyCredentialsReadyUi(loc["OAuthDlgAlreadyConfigured"]);
        }
        else
        {
            FirstTimeBanner.Visibility = Visibility.Visible;
            AlreadyConfiguredBanner.Visibility = Visibility.Collapsed;
            SetupStepsExpander.IsExpanded = true;
            StatusFileText.Text = loc["OAuthDlgDropPrompt"];
            BrowseBtnText.Text = loc["OAuthDlgBrowseBtn"];
        }

        RefreshStepVisuals();
    }

    private void OnOpenStep1ProjectClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.CreateProjectUrl);
        MarkStepDone(0);
    }

    private void OnOpenStep2DriveApiClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.EnableDriveApiUrl);
        MarkStepDone(1);
    }

    private void OnOpenStep3OverviewClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.AuthOverviewUrl);
    }

    private void OnOpenStep3AudienceClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.AuthAudienceUrl);
        MarkStepDone(2);
    }

    private void OnOpenStep4ClientsClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.AuthClientsUrl);
        MarkStepDone(3);
    }

    private void OnToggleStepBadgeClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && int.TryParse(tag, out int stepNumber) && stepNumber is >= 1 and <= 4)
        {
            _stepDone[stepNumber - 1] = !_stepDone[stepNumber - 1];
            RefreshStepVisuals();
        }
    }

    private void MarkStepDone(int zeroBasedIndex)
    {
        if (zeroBasedIndex is < 0 or >= 5) return;
        _stepDone[zeroBasedIndex] = true;
        RefreshStepVisuals();
    }

    private void RefreshStepVisuals()
    {
        SetBadgeVisual(Step1PendingBadge, Step1DoneBadge, _stepDone[0]);
        SetBadgeVisual(Step2PendingBadge, Step2DoneBadge, _stepDone[1]);
        SetBadgeVisual(Step3PendingBadge, Step3DoneBadge, _stepDone[2]);
        SetBadgeVisual(Step4PendingBadge, Step4DoneBadge, _stepDone[3]);
        SetBadgeVisual(Step5PendingBadge, Step5DoneBadge, _stepDone[4]);

        int doneCount = _stepDone.Count(done => done);
        StepProgressBadgeText.Text = LocalizationService.Instance.Format("OAuthDlgProgressFormat", doneCount);
    }

    private static void SetBadgeVisual(Border pendingBadge, Border doneBadge, bool isDone)
    {
        pendingBadge.Visibility = isDone ? Visibility.Collapsed : Visibility.Visible;
        doneBadge.Visibility = isDone ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyCredentialsReadyUi(string statusMessage)
    {
        var loc = LocalizationService.Instance;
        StatusFileText.Text = statusMessage;
        BrowseBtnText.Text = loc["OAuthDlgReplaceJsonBtn"];
        DropZoneUploadIcon.Visibility = Visibility.Collapsed;
        DropZoneReadyIcon.Visibility = Visibility.Visible;
        _stepDone[4] = true;
        RefreshStepVisuals();
    }

    private void OnDropZoneDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void OnDropZoneDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var first = items.FirstOrDefault();
        if (first is not null && !string.IsNullOrWhiteSpace(first.Path))
        {
            await ImportFileAsync(first.Path);
        }
    }

    private async void OnBrowseJsonClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is null) return;
        IntPtr hwnd = WindowNative.GetWindowHandle(App.MainAppWindow);
        string? jsonPath = NativeFileDialogs.PickJsonFile(hwnd, LocalizationService.Instance["OAuthDlgPickJsonTitle"]);
        if (!string.IsNullOrWhiteSpace(jsonPath))
        {
            await ImportFileAsync(jsonPath);
        }
    }

    private async Task ImportFileAsync(string path)
    {
        try
        {
            ClearErrorUi();
            await Task.Run(() => _viewModel.AuthService.ImportCredentialsJsonAsync(path));
            for (int i = 0; i < _stepDone.Length; i++)
            {
                _stepDone[i] = true;
            }
            ApplyCredentialsReadyUi(LocalizationService.Instance.Format("OAuthDlgImportedFormat", Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            var loc = LocalizationService.Instance;
            bool isClientTypeIssue = ex.Message == loc["OAuthDlgServiceAccountNotSupported"] ||
                                     ex.Message == loc["OAuthDlgWebClientNotSupported"];
            ShowErrorUi(
                ex.Message,
                isClientTypeIssue ? GoogleOAuthGuideUrls.AuthClientsUrl : null,
                isClientTypeIssue ? loc["OAuthDlgFixClientTypeLink"] : null);
        }
    }

    private void OnRecoveryActionClicked(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_pendingRecoveryUrl))
        {
            NativeFileDialogs.OpenUrlOffThread(_pendingRecoveryUrl);
        }
    }

    private void OnCancelLoginClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            _loginCts?.Cancel();
        }
        catch
        {
        }
    }

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        try
        {
            _loginCts?.Cancel();
            _loginCts?.Dispose();
            _loginCts = null;
        }
        catch
        {
        }
    }

    private void ClearErrorUi()
    {
        ErrorCard.Visibility = Visibility.Collapsed;
        RecoveryActionBtn.Visibility = Visibility.Collapsed;
        _pendingRecoveryUrl = null;
    }

    private void ShowErrorUi(string message, string? recoveryUrl, string? recoveryLabel)
    {
        ErrorText.Text = message;
        ErrorCard.Visibility = Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(recoveryUrl) && !string.IsNullOrWhiteSpace(recoveryLabel))
        {
            _pendingRecoveryUrl = recoveryUrl;
            RecoveryActionBtnText.Text = recoveryLabel;
            RecoveryActionBtn.Visibility = Visibility.Visible;
        }
        else
        {
            _pendingRecoveryUrl = null;
            RecoveryActionBtn.Visibility = Visibility.Collapsed;
        }

        WizardScrollViewer.ChangeView(null, WizardScrollViewer.ScrollableHeight, null);
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        var loc = LocalizationService.Instance;
        try
        {
            ClearErrorUi();

            if (!_viewModel.AuthService.HasConfiguredCredentials())
            {
                args.Cancel = true;
                ShowErrorUi(loc["OAuthDlgImportFirstError"], recoveryUrl: null, recoveryLabel: null);
                return;
            }

            _loginCts?.Dispose();
            _loginCts = new CancellationTokenSource();
            var ct = _loginCts.Token;

            ConnectingStrip.Visibility = Visibility.Visible;
            WizardScrollViewer.ChangeView(null, WizardScrollViewer.ScrollableHeight, null);

            var account = await Task.Run(() => _viewModel.AuthService.ConnectNewAccountAsync(cancellationToken: ct), ct);
            // Clean up legacy sv_ remote entry if an Rclone account was seamlessly upgraded in-place
            _viewModel.RcloneService.RemoveRemoteFromConfig($"sv_{account.AccountId}");

            await _viewModel.ReloadAccountsAsync();
            _ = Task.Run(async () =>
            {
                try
                {
                    int indexed = await _viewModel.SyncCloudIndexForAccountAsync(account).ConfigureAwait(false);
                    await _viewModel.ReloadAccountsAsync().ConfigureAwait(false);
                    await _viewModel.ScanAllSourcesAndRebuildTimelineAsync().ConfigureAwait(false);
                    _viewModel.RaiseToast(loc.Format("OAuthDlgActiveToastFormat", account.Email, indexed));
                }
                catch (Exception syncEx)
                {
                    AppDiagnosticsLogger.LogError("AuthSync", $"Failed to sync initial index for {account.Email}", ex: syncEx);
                    _viewModel.RaiseToast(loc.Format("OAuthDlgSyncErrorToastFormat", account.Email, syncEx.Message));
                }
            });
            _viewModel.RaiseToast(loc.Format("OAuthDlgSwitchedToastFormat", account.Email));
        }
        catch (OperationCanceledException)
        {
            args.Cancel = true;
            ShowErrorUi(loc["OAuthDlgLoginCancelled"], recoveryUrl: null, recoveryLabel: null);
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            var diagnosis = GoogleAuthService.DiagnoseAuthError(ex.Message, loc);
            ShowErrorUi(diagnosis.FriendlyMessage, diagnosis.RecoveryUrl, diagnosis.RecoveryActionLabel);
        }
        finally
        {
            ConnectingStrip.Visibility = Visibility.Collapsed;
            _loginCts?.Dispose();
            _loginCts = null;
            deferral.Complete();
        }
    }
}
