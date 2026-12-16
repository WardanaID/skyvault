using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.Helpers;
using SkyVault.Core.Localization;
using SkyVault.Core.Services;

namespace SkyVault.App.Views.Dialogs;

public sealed partial class OAuthSetupStepsGuideControl : UserControl
{
    public event EventHandler<int>? StepBadgeToggled;
    public event EventHandler<int>? StepCompleted;

    public bool IsExpanded
    {
        get => SetupStepsExpander.IsExpanded;
        set => SetupStepsExpander.IsExpanded = value;
    }

    public OAuthSetupStepsGuideControl()
    {
        InitializeComponent();
    }

    public void ApplyLocalizedStrings(LocalizationService loc)
    {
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
    }

    public void UpdateStepVisuals(bool step1Done, bool step2Done, bool step3Done, bool step4Done)
    {
        SetBadgeVisual(Step1PendingBadge, Step1DoneBadge, step1Done);
        SetBadgeVisual(Step2PendingBadge, Step2DoneBadge, step2Done);
        SetBadgeVisual(Step3PendingBadge, Step3DoneBadge, step3Done);
        SetBadgeVisual(Step4PendingBadge, Step4DoneBadge, step4Done);
    }

    private static void SetBadgeVisual(Border pendingBadge, Border doneBadge, bool isDone)
    {
        pendingBadge.Visibility = isDone ? Visibility.Collapsed : Visibility.Visible;
        doneBadge.Visibility = isDone ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOpenStep1ProjectClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.CreateProjectUrl);
        StepCompleted?.Invoke(this, 0);
    }

    private void OnOpenStep2DriveApiClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.EnableDriveApiUrl);
        StepCompleted?.Invoke(this, 1);
    }

    private void OnOpenStep3OverviewClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.AuthOverviewUrl);
    }

    private void OnOpenStep3AudienceClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.AuthAudienceUrl);
        StepCompleted?.Invoke(this, 2);
    }

    private void OnOpenStep4ClientsClicked(object sender, RoutedEventArgs e)
    {
        NativeFileDialogs.OpenUrlOffThread(GoogleOAuthGuideUrls.AuthClientsUrl);
        StepCompleted?.Invoke(this, 3);
    }

    private void OnToggleStepBadgeClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && int.TryParse(tag, out int stepNumber) && stepNumber is >= 1 and <= 4)
        {
            StepBadgeToggled?.Invoke(this, stepNumber);
        }
    }
}
