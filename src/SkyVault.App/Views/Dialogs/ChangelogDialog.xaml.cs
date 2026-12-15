using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Controls;
using SkyVault.App.Helpers;
using SkyVault.App.Services;
using SkyVault.App.ViewModels;
using SkyVault.Core.Localization;
using SkyVault.Core.Services;
using Windows.UI;

namespace SkyVault.App.Views.Dialogs;

public sealed partial class ChangelogDialog : ContentDialog
{
    private readonly MainViewModel _viewModel;
    private bool _isLoading;

    public ChangelogDialog(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();

        var loc = LocalizationService.Instance;
        Title = loc["ChangelogDialogTitle"];
        CloseButtonText = loc.Close;
        RefreshBtnText.Text = loc.Refresh;
        LoadingText.Text = loc["SettingsChangelogLoading"];

        // Show cached/embedded entries immediately, then refresh from GitHub Releases
        var immediate = _viewModel.UpdateService.GetCachedOrEmbeddedChangelogs();
        RenderEntries(immediate);
        _ = LoadChangelogsAsync(forceRefresh: false);
    }

    private async Task LoadChangelogsAsync(bool forceRefresh)
    {
        if (_isLoading) return;
        _isLoading = true;
        RefreshBtn.IsEnabled = false;
        LoadingRow.Visibility = ReleasesHostStack.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        try
        {
            var entries = await _viewModel.LoadReleaseChangelogsAsync(forceRefresh);
            DispatcherQueue.TryEnqueue(() =>
            {
                RenderEntries(entries);
                if (forceRefresh)
                {
                    _viewModel.RaiseToast(LocalizationService.Instance["SettingsChangelogRefreshedToast"]);
                }
            });
        }
        finally
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _isLoading = false;
                RefreshBtn.IsEnabled = true;
                LoadingRow.Visibility = Visibility.Collapsed;
            });
        }
    }

    private void RenderEntries(IReadOnlyList<AppReleaseChangelogEntry> entries)
    {
        var loc = LocalizationService.Instance;
        string installedVer = AppUpdateService.GetCurrentVersionString();
        SubtitleText.Text = loc.Format("ChangelogDialogSubtitleFormat", entries.Count, installedVer);

        ReleasesHostStack.Children.Clear();
        bool isLight = ActualTheme == ElementTheme.Light;

        Brush cardBg = isLight
            ? new SolidColorBrush(Color.FromArgb(240, 248, 250, 252))
            : new SolidColorBrush(Color.FromArgb(140, 30, 41, 59));
        Brush cardBorder = isLight
            ? new SolidColorBrush(Color.FromArgb(45, 15, 23, 42))
            : new SolidColorBrush(Color.FromArgb(55, 148, 163, 184));
        Brush secondaryFg = isLight
            ? new SolidColorBrush(Color.FromArgb(255, 71, 85, 105))
            : new SolidColorBrush(Color.FromArgb(255, 148, 163, 184));
        Brush accentFg = isLight
            ? new SolidColorBrush(Color.FromArgb(255, 2, 132, 199))
            : new SolidColorBrush(Color.FromArgb(255, 56, 189, 248));
        Brush accentBg = new SolidColorBrush(Color.FromArgb(38, 56, 189, 248));
        Brush emeraldFg = isLight
            ? new SolidColorBrush(Color.FromArgb(255, 5, 150, 105))
            : new SolidColorBrush(Color.FromArgb(255, 16, 185, 129));
        Brush emeraldBg = new SolidColorBrush(Color.FromArgb(38, 16, 185, 129));

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            var headerGrid = new Grid { ColumnSpacing = 8 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel { Spacing = 4 };
            var badgeRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };

            badgeRow.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(entry.Title) ? $"SkyVault v{entry.Version}" : entry.Title,
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center
            });

            badgeRow.Children.Add(CreatePill($"v{entry.Version}", accentBg, accentFg));

            if (i == 0)
            {
                badgeRow.Children.Add(CreatePill(loc["ChangelogLatestBadge"], emeraldBg, emeraldFg));
            }

            if (entry.IsCurrentVersion)
            {
                badgeRow.Children.Add(CreatePill(loc["ChangelogInstalledBadge"], accentBg, accentFg));
            }

            titleStack.Children.Add(badgeRow);

            if (entry.PublishedAtUtc.HasValue)
            {
                titleStack.Children.Add(new TextBlock
                {
                    Text = entry.PublishedAtUtc.Value.ToLocalTime().ToString("dd MMMM yyyy", loc.CurrentCulture),
                    FontSize = 11.5,
                    Foreground = secondaryFg
                });
            }

            Grid.SetColumn(titleStack, 0);
            headerGrid.Children.Add(titleStack);

            if (!string.IsNullOrWhiteSpace(entry.HtmlReleaseUrl))
            {
                string capturedUrl = entry.HtmlReleaseUrl!;
                var linkBtn = new HyperlinkButton
                {
                    Content = loc["ChangelogViewOnGitHub"],
                    FontSize = 11.5,
                    Padding = new Thickness(6, 2, 6, 2),
                    VerticalAlignment = VerticalAlignment.Top
                };
                linkBtn.Click += (_, _) => NativeFileDialogs.OpenUrlOffThread(capturedUrl);
                Grid.SetColumn(linkBtn, 1);
                headerGrid.Children.Add(linkBtn);
            }

            var markdownView = new MarkdownTextView
            {
                Markdown = string.IsNullOrWhiteSpace(entry.BodyMarkdown)
                    ? loc["UpdateDlgDefaultNotes"]
                    : entry.BodyMarkdown.Trim(),
                BaseFontSize = 12.5
            };

            var cardBody = new StackPanel { Spacing = 10 };
            cardBody.Children.Add(headerGrid);
            cardBody.Children.Add(new MenuFlyoutSeparator());
            cardBody.Children.Add(markdownView);

            var cardBorderControl = new Border
            {
                Padding = new Thickness(15, 13, 15, 13),
                CornerRadius = new CornerRadius(10),
                Background = cardBg,
                BorderBrush = i == 0 ? emeraldFg : cardBorder,
                BorderThickness = new Thickness(1),
                Child = cardBody
            };

            ReleasesHostStack.Children.Add(cardBorderControl);
        }

        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(ReleasesHostStack);
        }
    }

    private static Border CreatePill(string text, Brush background, Brush foreground)
    {
        return new Border
        {
            Padding = new Thickness(8, 2, 8, 2),
            CornerRadius = new CornerRadius(10),
            Background = background,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = foreground
            }
        };
    }

    private async void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        await LoadChangelogsAsync(forceRefresh: true);
    }
}
