using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SkyVault.App.Controls;
using SkyVault.App.Services;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.Views;

public sealed partial class FlightMapPage
{
    private const double ClusterScrollLoadThresholdPx = 84.0;
    private List<UnifiedFootageItem> _activeClusterOrderedItems = [];
    private int _renderedClusterRowCount;
    private bool _isAppendingClusterBatch;

    private void PopulatePreviewCard(FlightMapNode node, UnifiedFootageItem? spotlight)
    {
        UnsubscribeActivePreviewProperties();
        ClearClusterRowVisuals();

        var loc = ViewModel.Loc;
        var primary = spotlight ?? node.PrimaryItem;

        if (!node.IsCluster)
        {
            FlightPreviewCard.SingleFootagePanel.Visibility = Visibility.Visible;
            FlightPreviewCard.ClusterFootagePanel.Visibility = Visibility.Collapsed;
            UpdatePinnedCardButtonsVisibility();

            BindSingleFootageCard(primary);
            SubscribePreviewItemChanges(primary, () =>
            {
                if (_activeNode is not null && !_activeNode.IsCluster && _activeNode.PrimaryItem.UniqueKey == primary.UniqueKey)
                {
                    BindSingleFootageCard(primary);
                }
            });
        }
        else
        {
            FlightPreviewCard.SingleFootagePanel.Visibility = Visibility.Collapsed;
            FlightPreviewCard.ClusterFootagePanel.Visibility = Visibility.Visible;
            UpdatePinnedCardButtonsVisibility();
            FlightPreviewCard.ZoomClusterButton.Visibility = node.CanZoomToSeparate ? Visibility.Visible : Visibility.Collapsed;

            string locTitle = node.Items
                .Select(i => i.LocationName)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
                ?? FormatLatLonLabel(node.AnchorLatitude, node.AnchorLongitude);

            FlightPreviewCard.ClusterLocationLabel.Text = locTitle;
            FlightPreviewCard.ClusterCountSubtitleLabel.Text = loc.Format("FlightMapClusterCountFormat", node.Count);

            _activeClusterOrderedItems = FlightMapEngine.OrderClusterItemsForProgressiveDisplay(node.Items, primary);
            _renderedClusterRowCount = 0;

            // Reset scroll position to top and render only the first lightweight chunk (zero hover lag on 99+ clusters!)
            FlightPreviewCard.ClusterScrollViewer.ChangeView(null, 0.0, null, disableAnimation: true);
            AppendNextClusterRowBatch();

            UpdateClusterTelemetryBanner(primary, isLoading: primary.HasSrt && ViewModel.TryGetCachedFlightTrajectory(primary) is null);
        }
    }

    private void AppendNextClusterRowBatch()
    {
        if (_isAppendingClusterBatch || _activeNode is not { IsCluster: true })
        {
            return;
        }

        int total = _activeClusterOrderedItems.Count;
        if (_renderedClusterRowCount >= total)
        {
            UpdateClusterLoadMoreFooter();
            return;
        }

        _isAppendingClusterBatch = true;
        try
        {
            int nextEnd = FlightMapEngine.ComputeNextClusterBatchEndIndex(_renderedClusterRowCount, total);
            string? spotlightKey = _spotlightItem?.UniqueKey;

            for (int i = _renderedClusterRowCount; i < nextEnd; i++)
            {
                var item = _activeClusterOrderedItems[i];
                var row = BuildClusterFootageRow(
                    item,
                    isSpotlight: string.Equals(item.UniqueKey, spotlightKey, StringComparison.Ordinal));
                _clusterRowBorders[item.UniqueKey] = row;
                FlightPreviewCard.ClusterItemsContainer.Children.Add(row);
            }

            _renderedClusterRowCount = nextEnd;
            UpdateClusterLoadMoreFooter();
        }
        finally
        {
            _isAppendingClusterBatch = false;
        }
    }

    private void UpdateClusterLoadMoreFooter()
    {
        int total = _activeClusterOrderedItems.Count;
        if (_renderedClusterRowCount < total)
        {
            FlightPreviewCard.ClusterLoadMoreLabel.Text = ViewModel.Loc.Format(
                "FlightMapClusterLoadedMoreFormat",
                _renderedClusterRowCount,
                total);
            FlightPreviewCard.ClusterLoadMoreButton.Visibility = Visibility.Visible;
        }
        else
        {
            FlightPreviewCard.ClusterLoadMoreButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnClusterItemsScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_isAppendingClusterBatch ||
            _activeNode is not { IsCluster: true } ||
            _renderedClusterRowCount >= _activeClusterOrderedItems.Count)
        {
            return;
        }

        var sv = FlightPreviewCard.ClusterScrollViewer;
        if (sv.ScrollableHeight > 0.5 && sv.VerticalOffset >= sv.ScrollableHeight - ClusterScrollLoadThresholdPx)
        {
            AppendNextClusterRowBatch();
        }
    }

    private void OnClusterLoadMoreClicked(object sender, RoutedEventArgs e)
    {
        AppendNextClusterRowBatch();
    }

    private void ClearClusterRowVisuals()
    {
        _activeClusterOrderedItems = [];
        _renderedClusterRowCount = 0;
        _isAppendingClusterBatch = false;

        foreach (var img in _clusterRowImages)
        {
            ClearImageSource(img);
        }
        _clusterRowImages.Clear();

        foreach (var row in _clusterRowBorders.Values)
        {
            row.PointerEntered -= OnClusterRowPointerEntered;
            row.Tapped -= OnClusterRowTapped;
        }
        _clusterRowBorders.Clear();
        FlightPreviewCard.ClusterItemsContainer.Children.Clear();
        FlightPreviewCard.ClusterLoadMoreButton.Visibility = Visibility.Collapsed;
    }

    private void BindSingleFootageCard(UnifiedFootageItem item)
    {
        var loc = ViewModel.Loc;
        FlightPreviewCard.SingleFileNameLabel.Text = item.FileName;

        string captureDate = item.CaptureTimeLocal.ToString("dd MMM yyyy • HH:mm", loc.CurrentCulture);
        FlightPreviewCard.SingleDateSizeLabel.Text = $"{captureDate}  •  {item.FormattedSize}";

        FlightPreviewCard.SingleResolutionBadge.Text = item.HasSidecarBadge
            ? $"{item.ResolutionBadge} • {item.SidecarBadgeText}"
            : item.ResolutionBadge;

        if (!string.IsNullOrWhiteSpace(item.FormattedDuration))
        {
            FlightPreviewCard.SingleDurationLabel.Text = item.FormattedDuration;
            FlightPreviewCard.SingleDurationBadge.Visibility = Visibility.Visible;
        }
        else
        {
            FlightPreviewCard.SingleDurationBadge.Visibility = Visibility.Collapsed;
        }

        FlightPreviewCard.SingleSyncIcon.Status = item.SyncStatus;
        FlightPreviewCard.SingleSyncIcon.IsRemovable = item.IsRemovableSource;
        FlightPreviewCard.SingleSyncIcon.CloudEmail = item.CloudAccountEmail;

        FlightPreviewCard.SingleLocationLabel.Text = item.HasLocation
            ? item.LocationName!
            : FormatLatLonLabel(item.Latitude ?? 0, item.Longitude ?? 0);

        SetImageSourceSafe(FlightPreviewCard.SingleThumbnail, item.EffectiveThumbnailPath, decodeWidth: 360);
        ViewModel.PrioritizeThumbnailExtraction(item);

        var cached = ViewModel.TryGetCachedFlightTrajectory(item);
        if (cached is not null)
        {
            ApplySingleTrajectoryStats(cached);
        }
        else if (item.HasSrt)
        {
            FlightPreviewCard.ShowSingleTrajectoryLoading();
            FlightPreviewCard.FocusSingleTrajectoryButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            FlightPreviewCard.SingleTrajectoryLoading.Visibility = Visibility.Collapsed;
            FlightPreviewCard.SingleTrajectoryStats.Visibility = Visibility.Collapsed;
            FlightPreviewCard.SingleNoTrajectoryLabel.Visibility = Visibility.Visible;
            FlightPreviewCard.FocusSingleTrajectoryButton.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplySingleTrajectoryStats(DroneTrajectorySummary trajectory)
    {
        var loc = ViewModel.Loc;
        FlightPreviewCard.SingleTrajectoryLoading.Visibility = Visibility.Collapsed;

        if (!trajectory.HasValidCoordinates)
        {
            FlightPreviewCard.SingleTrajectoryStats.Visibility = Visibility.Collapsed;
            FlightPreviewCard.SingleNoTrajectoryLabel.Visibility = Visibility.Visible;
            FlightPreviewCard.FocusSingleTrajectoryButton.Visibility = Visibility.Collapsed;
            return;
        }

        FlightPreviewCard.SingleNoTrajectoryLabel.Visibility = Visibility.Collapsed;
        FlightPreviewCard.SingleTrajectoryStats.Visibility = Visibility.Visible;
        FlightPreviewCard.FocusSingleTrajectoryButton.Visibility = trajectory.SpanMeters >= 4.0 ? Visibility.Visible : Visibility.Collapsed;

        string distText = FlightMapEngine.FormatDistanceCompact(trajectory.TotalPathLengthMeters, loc.IsIndonesian);
        FlightPreviewCard.SinglePathDistanceLabel.Text = trajectory.TotalPathLengthMeters >= 2.0
            ? loc.Format("FlightMapPathLengthFormat", distText)
            : distText;

        double? maxAlt = FlightMapEngine.ComputeMaxRelativeAltitude(trajectory);
        if (maxAlt.HasValue && maxAlt.Value > 0.5)
        {
            FlightPreviewCard.SingleMaxAltSep.Visibility = Visibility.Visible;
            FlightPreviewCard.SingleMaxAltLabel.Visibility = Visibility.Visible;
            FlightPreviewCard.SingleMaxAltLabel.Text = loc.Format("FlightMapMaxAltFormat", maxAlt.Value);
        }
        else
        {
            FlightPreviewCard.SingleMaxAltSep.Visibility = Visibility.Collapsed;
            FlightPreviewCard.SingleMaxAltLabel.Visibility = Visibility.Collapsed;
        }
    }

    private Border BuildClusterFootageRow(UnifiedFootageItem item, bool isSpotlight)
    {
        var loc = ViewModel.Loc;
        var rowGrid = new Grid { ColumnSpacing = 9 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbGrid = new Grid
        {
            Height = 44,
            CornerRadius = new CornerRadius(6),
            Background = ThumbBackdropBrush
        };
        thumbGrid.Children.Add(new VaultIcon
        {
            Symbol = VaultSymbol.Video,
            FontSize = 14,
            Opacity = 0.3,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });

        var thumbImg = new Image { Stretch = Stretch.UniformToFill };
        SetImageSourceSafe(thumbImg, item.EffectiveThumbnailPath, decodeWidth: 160);
        ViewModel.PrioritizeThumbnailExtraction(item);
        _clusterRowImages.Add(thumbImg);
        thumbGrid.Children.Add(thumbImg);

        if (!string.IsNullOrWhiteSpace(item.FormattedDuration))
        {
            thumbGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 3, 3),
                Padding = new Thickness(4, 1, 4, 1),
                CornerRadius = new CornerRadius(4),
                Background = DurationPillBgBrush,
                Child = new TextBlock
                {
                    Text = item.FormattedDuration,
                    FontSize = 9,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = WhiteBrush
                }
            });
        }

        Grid.SetColumn(thumbGrid, 0);
        rowGrid.Children.Add(thumbGrid);

        var infoStack = new StackPanel { Spacing = 1.5, VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(new TextBlock
        {
            Text = item.FileName,
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        string dateLine = item.CaptureTimeLocal.ToString("dd MMM yyyy • HH:mm", loc.CurrentCulture);
        infoStack.Children.Add(new TextBlock
        {
            Text = $"{dateLine} • {item.ResolutionBadge}",
            FontSize = 10,
            Opacity = 0.78,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        if (item.HasSrt)
        {
            var cachedTraj = ViewModel.TryGetCachedFlightTrajectory(item);
            string srtMeta = cachedTraj is { HasValidCoordinates: true }
                ? loc.Format("FlightMapPathLengthFormat", FlightMapEngine.FormatDistanceCompact(cachedTraj.TotalPathLengthMeters, loc.IsIndonesian))
                : "SRT";
            infoStack.Children.Add(new TextBlock
            {
                Text = srtMeta,
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = CyanTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        Grid.SetColumn(infoStack, 1);
        rowGrid.Children.Add(infoStack);

        var syncIcon = new SyncStatusIcon
        {
            Status = item.SyncStatus,
            IsRemovable = item.IsRemovableSource,
            CloudEmail = item.CloudAccountEmail,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(syncIcon, 2);
        rowGrid.Children.Add(syncIcon);

        var rowBorder = new Border
        {
            Padding = new Thickness(7, 6, 8, 6),
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Tag = item,
            Child = rowGrid
        };
        ApplyClusterRowVisualState(rowBorder, isSpotlight);

        rowBorder.PointerEntered += OnClusterRowPointerEntered;
        rowBorder.Tapped += OnClusterRowTapped;

        SubscribePreviewItemChanges(item, () => SetImageSourceSafe(thumbImg, item.EffectiveThumbnailPath, decodeWidth: 160));
        if (UiScalingService.Instance.ShouldApplyTextScale)
        {
            UiScalingService.Instance.ApplyTextScaleToSubtree(rowBorder);
        }
        return rowBorder;
    }

    private void ApplyClusterRowVisualState(Border rowBorder, bool isSpotlight)
    {
        if (isSpotlight)
        {
            rowBorder.Background = SpotlightRowBgBrush;
            rowBorder.BorderBrush = SpotlightRowBorderBrush;
        }
        else
        {
            rowBorder.Background = ActualTheme == ElementTheme.Light ? RowLightBgBrush : RowDarkBgBrush;
            rowBorder.BorderBrush = TransparentBrush;
        }
    }

    private void OnClusterRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        UpdateCursorSafe(InputSystemCursorShape.Hand);
        if (sender is not Border { Tag: UnifiedFootageItem item } || _activeNode is null) return;
        if (_spotlightItem?.UniqueKey == item.UniqueKey) return;

        _spotlightItem = item;
        foreach (var kv in _clusterRowBorders)
        {
            ApplyClusterRowVisualState(kv.Value, string.Equals(kv.Key, item.UniqueKey, StringComparison.Ordinal));
        }

        _pulseLat = item.Latitude ?? _activeNode.AnchorLatitude;
        _pulseLon = item.Longitude ?? _activeNode.AnchorLongitude;
        UpdateGpuTakeoffPulsePosition();

        _ = LoadAndAnimateTrajectoriesForNodeAsync(_activeNode, item);
    }

    private void OnClusterRowTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not Border { Tag: UnifiedFootageItem item }) return;
        e.Handled = true;
        IReadOnlyList<UnifiedFootageItem> playlist = _activeNode is not null
            ? _activeNode.Items
            : _filteredMappedItems;
        OpenFootageInViewer(item, playlist);
    }

    private void UpdateClusterTelemetryBanner(UnifiedFootageItem spotlight, bool isLoading, DroneTrajectorySummary? loaded = null)
    {
        var loc = ViewModel.Loc;
        FlightPreviewCard.ClusterTrajectoryLoading.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        FlightPreviewCard.ClusterTrajectorySummaryLabel.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;

        if (isLoading) return;

        if (loaded is { HasValidCoordinates: true })
        {
            string dist = FlightMapEngine.FormatDistanceCompact(loaded.TotalPathLengthMeters, loc.IsIndonesian);
            double? maxAlt = FlightMapEngine.ComputeMaxRelativeAltitude(loaded);
            string altSuffix = maxAlt.HasValue && maxAlt.Value > 0.5
                ? $"  •  {loc.Format("FlightMapMaxAltFormat", maxAlt.Value)}"
                : string.Empty;
            FlightPreviewCard.ClusterTrajectorySummaryLabel.Text = $"{spotlight.FileName}  •  {dist}{altSuffix}";
        }
        else
        {
            FlightPreviewCard.ClusterTrajectorySummaryLabel.Text = $"{spotlight.FileName}  •  {loc.FlightMapNoTrajectoryNote}";
        }
    }
}
