using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SkyVault.App.ViewModels;
using SkyVault.Core.Models;

namespace SkyVault.App.Views;

public sealed partial class TransfersPage : Page
{
    public MainViewModel ViewModel => App.ViewModel;
    private bool _loading = true;

    public TransfersPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _loading = true;
            JobsRepeater.ItemsSource = ViewModel.RunningAndQueuedJobs;
            SelectCurrentBandwidthOption();
            UpdatePauseLabel();
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _loading = false;
        };
        Unloaded += (_, _) =>
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        };
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsQueuePaused))
        {
            ViewModel.RunOnUi(UpdatePauseLabel);
        }
    }

    private void SelectCurrentBandwidthOption()
    {
        BandwidthUnlimitedItem.Content = ViewModel.Loc.SpeedUnlimited;
        BandwidthCombo.SelectedIndex = -1;

        string targetTag = ViewModel.Settings.BandwidthLimitKbps.ToString();
        for (int i = 0; i < BandwidthCombo.Items.Count; i++)
        {
            if (BandwidthCombo.Items[i] is ComboBoxItem cbi && string.Equals(cbi.Tag as string, targetTag, StringComparison.Ordinal))
            {
                BandwidthCombo.SelectedIndex = i;
                return;
            }
        }
        BandwidthCombo.SelectedIndex = 0;
    }

    private void OnPauseResumeClicked(object sender, RoutedEventArgs e)
    {
        ViewModel.TogglePauseQueue();
        UpdatePauseLabel();
    }

    private void UpdatePauseLabel()
    {
        PauseResumeBtnText.Text = ViewModel.IsQueuePaused
            ? ViewModel.Loc["TransfersResumeAll"]
            : ViewModel.Loc["TransfersPauseAll"];
    }

    private async void OnBandwidthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (BandwidthCombo.SelectedItem is ComboBoxItem cbi && long.TryParse(cbi.Tag as string, out long kbps))
        {
            ViewModel.Settings.BandwidthLimitKbps = kbps;
            await ViewModel.Database.SaveSettingsAsync(ViewModel.Settings);
        }
    }

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (JobsRepeater is null || sender is not RadioButton rb || rb.Tag is not string tag) return;
        JobsRepeater.ItemsSource = tag switch
        {
            "Completed" => ViewModel.CompletedJobs,
            "Failed" => ViewModel.FailedJobs,
            _ => ViewModel.RunningAndQueuedJobs
        };
    }

    private async void OnClearCompletedClicked(object sender, RoutedEventArgs e)
    {
        await ViewModel.Database.DeleteCompletedJobsAsync();
        ViewModel.CompletedJobs.Clear();
    }

    private async void OnCancelJobClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is UploadJobRecord job)
        {
            await ViewModel.CancelJobAsync(job);
        }
    }

    private async void OnRetryJobClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is UploadJobRecord job)
        {
            await ViewModel.RetryJobAsync(job);
            TabActiveBtn.IsChecked = true;
            JobsRepeater.ItemsSource = ViewModel.RunningAndQueuedJobs;
        }
    }

    private void OnCopyJobErrorClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is UploadJobRecord job)
        {
            ViewModel.CopyJobErrorToClipboard(job);
        }
    }

    private async void OnViewJobDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is UploadJobRecord job && App.MainAppWindow is not null)
        {
            await App.MainAppWindow.ShowDiagnosticsLogDialogAsync(job.FileName);
        }
    }

    private async void OnOpenFullDiagnosticsLogClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainAppWindow is not null)
        {
            await App.MainAppWindow.ShowDiagnosticsLogDialogAsync();
        }
    }
}
