using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay
{
    private const double BaseTelemetryBottomMargin = 18.0;
    private const double DefaultTransportBarClearance = 132.0;
    private const double TransportBarTopGap = 14.0;
    private const double MiniMapLeftMargin = 14.0;
    private const double TelemetryRightSafeMargin = 14.0;
    private const double TelemetryHorizontalGap = 12.0;
    private const double TelemetryStackedVerticalGap = 10.0;
    private const double TelemetryLayoutHysteresis = 16.0;

    private Vector3 _currentHudTranslation;
    private Vector3 _currentMapTranslation;
    private bool _isHudCompact;
    private bool _isMapStackedAboveHud;
    private double _measuredWideHudWidth = 560.0;
    private double _measuredCompactHudWidth = 316.0;

    private void OnMediaStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isComponentInitialized) return;
        EnsureTransportControlsHooked();
        UpdateTelemetryVerticalOffset();
    }

    private void OnMediaViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 1 && e.NewSize.Height > 1)
        {
            MediaViewportClipGrid.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
            };
        }
    }

    private void OnTelemetryOverlaySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isComponentInitialized) return;
        UpdateTelemetryVerticalOffset();
    }

    private void OnTelemetryMiniMapExpandedChanged(object? sender, bool isExpanded)
    {
        if (!_isComponentInitialized) return;
        UpdateTelemetryVerticalOffset();
    }

    private void ApplyHudCompactLayout(bool isCompact)
    {
        _isHudCompact = isCompact;
        TelemetryHudPanel.SetCompactLayout(isCompact);
    }

    private void UpdateTelemetryVerticalOffset(bool forceImmediate = false)
    {
        if (!_isComponentInitialized || TelemetryHudPanel is null || TelemetryMiniMap is null || MediaStageContainer is null) return;

        bool controlsVisible = IsMediaTransportBarCurrentlyVisible();
        float baseOffsetY = 0f;

        if (controlsVisible)
        {
            double occupiedBottom = MeasureTransportBarOccupiedBottomHeight();
            double desiredBottomDistance = occupiedBottom + TransportBarTopGap;
            double upwardShift = Math.Max(0.0, desiredBottomDistance - BaseTelemetryBottomMargin);
            baseOffsetY = -(float)Math.Round(upwardShift);
        }

        bool hudVisible = TelemetryHudPanel.Visibility == Visibility.Visible;
        bool mapVisible = TelemetryMiniMap.Visibility == Visibility.Visible;
        double stageW = MediaStageContainer.ActualWidth;
        double stageH = MediaStageContainer.ActualHeight;

        if (stageW > 60.0)
        {
            TelemetryHudPanel.MaxWidth = Math.Max(220.0, stageW - (MiniMapLeftMargin + TelemetryRightSafeMargin));
        }

        if (hudVisible && TelemetryHudPanel.ActualWidth > 120.0)
        {
            if (_isHudCompact)
            {
                _measuredCompactHudWidth = Math.Clamp(TelemetryHudPanel.ActualWidth, 230.0, 420.0);
            }
            else
            {
                _measuredWideHudWidth = Math.Clamp(TelemetryHudPanel.ActualWidth, 420.0, 740.0);
            }
        }

        double mapW = mapVisible ? TelemetryMiniMap.TargetWidth : 0.0;
        double mapRight = mapVisible ? (MiniMapLeftMargin + mapW) : 0.0;

        bool nextCompact = _isHudCompact;
        bool nextStacked = _isMapStackedAboveHud;

        if (stageW > 60.0 && hudVisible)
        {
            double fullAvailW = stageW - (MiniMapLeftMargin + TelemetryRightSafeMargin);
            double fullWideThreshold = _isHudCompact
                ? _measuredWideHudWidth + TelemetryLayoutHysteresis
                : _measuredWideHudWidth;

            if (mapVisible)
            {
                double availBesideMap = stageW - mapRight - TelemetryHorizontalGap - TelemetryRightSafeMargin;
                double stackThreshold = _isMapStackedAboveHud
                    ? _measuredCompactHudWidth + TelemetryLayoutHysteresis
                    : _measuredCompactHudWidth;
                double compactBesideThreshold = _isHudCompact
                    ? _measuredWideHudWidth + TelemetryLayoutHysteresis
                    : _measuredWideHudWidth;

                if (availBesideMap < stackThreshold)
                {
                    // Stage is too narrow for side-by-side even with compact HUD -> stack mini-map above HUD
                    nextStacked = true;
                    nextCompact = fullAvailW < fullWideThreshold;
                }
                else
                {
                    // Side-by-side fits -> switch HUD to compact 2x2 mode when wide single-row doesn't fit beside map
                    nextStacked = false;
                    nextCompact = availBesideMap < compactBesideThreshold;
                }
            }
            else
            {
                nextStacked = false;
                nextCompact = fullAvailW < fullWideThreshold;
            }
        }
        else
        {
            nextStacked = false;
            nextCompact = false;
        }

        bool compactChanged = nextCompact != _isHudCompact;
        if (compactChanged)
        {
            ApplyHudCompactLayout(nextCompact);
        }
        _isMapStackedAboveHud = nextStacked;

        float hudOffsetX = 0f;
        float mapOffsetY = baseOffsetY;

        if (stageW > 60.0 && hudVisible && mapVisible)
        {
            if (_isMapStackedAboveHud)
            {
                hudOffsetX = 0f;
                double hudH = (!compactChanged && TelemetryHudPanel.ActualHeight > 20.0)
                    ? TelemetryHudPanel.ActualHeight
                    : (_isHudCompact ? 94.0 : 66.0);
                double stackedShift = hudH + TelemetryStackedVerticalGap;
                mapOffsetY = baseOffsetY - (float)Math.Round(stackedShift);

                if (stageH > 120.0)
                {
                    double mapH = TelemetryMiniMap.TargetHeight;
                    double maxUpwardFromBottom = Math.Max(0.0, stageH - BaseTelemetryBottomMargin - mapH - 12.0);
                    float minOffsetY = -(float)Math.Round(maxUpwardFromBottom);
                    if (mapOffsetY < minOffsetY)
                    {
                        mapOffsetY = minOffsetY;
                    }
                }
            }
            else
            {
                double effectiveHudW = (!compactChanged && TelemetryHudPanel.ActualWidth > 120.0)
                    ? TelemetryHudPanel.ActualWidth
                    : (_isHudCompact ? _measuredCompactHudWidth : _measuredWideHudWidth);

                double centeredLeft = (stageW - effectiveHudW) * 0.5;
                double minHudLeft = mapRight + TelemetryHorizontalGap;

                if (centeredLeft < minHudLeft)
                {
                    double maxHudRight = stageW - TelemetryRightSafeMargin;
                    double remainingCenter = (minHudLeft + maxHudRight) * 0.5;
                    double minCenter = minHudLeft + (effectiveHudW * 0.5);
                    double maxCenter = maxHudRight - (effectiveHudW * 0.5);
                    double targetCenter = maxCenter >= minCenter
                        ? Math.Clamp(remainingCenter, minCenter, maxCenter)
                        : minCenter;

                    hudOffsetX = (float)Math.Round(targetCenter - (stageW * 0.5));
                }
            }
        }

        var targetHudVec = new Vector3(hudOffsetX, baseOffsetY, 0f);
        var targetMapVec = new Vector3(0f, mapOffsetY, 0f);

        bool hudDelta = Vector3.DistanceSquared(targetHudVec, _currentHudTranslation) >= 0.25f;
        bool mapDelta = Vector3.DistanceSquared(targetMapVec, _currentMapTranslation) >= 0.25f;

        if (!forceImmediate && !hudDelta && !mapDelta)
        {
            UpdatePrevButtonClearance();
            return;
        }

        _currentHudTranslation = targetHudVec;
        _currentMapTranslation = targetMapVec;

        if (forceImmediate)
        {
            var savedHudTrans = TelemetryHudPanel.TranslationTransition;
            var savedMapTrans = TelemetryMiniMap.TranslationTransition;
            TelemetryHudPanel.TranslationTransition = null;
            TelemetryMiniMap.TranslationTransition = null;

            TelemetryHudPanel.Translation = targetHudVec;
            TelemetryMiniMap.Translation = targetMapVec;

            TelemetryHudPanel.TranslationTransition = savedHudTrans;
            TelemetryMiniMap.TranslationTransition = savedMapTrans;
        }
        else
        {
            TelemetryHudPanel.Translation = targetHudVec;
            TelemetryMiniMap.Translation = targetMapVec;
        }

        UpdatePrevButtonClearance();
    }

    private void UpdatePrevButtonClearance()
    {
        if (!_isComponentInitialized || PrevMediaBtn is null || TelemetryMiniMap is null || MediaStageContainer is null) return;

        if (TelemetryMiniMap.Visibility != Visibility.Visible)
        {
            if (PrevMediaBtn.Translation.Y != 0f)
            {
                PrevMediaBtn.Translation = Vector3.Zero;
            }
            return;
        }

        double stageH = MediaStageContainer.ActualHeight;
        if (stageH <= 100.0) return;

        double outerH = stageH + 36.0; // MediaStageContainer Margin="18"
        double mapHeight = TelemetryMiniMap.TargetHeight;
        double mapTopFromOuterBottom = 18.0 + BaseTelemetryBottomMargin + (-_currentMapTranslation.Y) + mapHeight;
        double mapTopY = outerH - mapTopFromOuterBottom;
        double prevBtnBottomY = (outerH * 0.5) + 23.0;

        if (prevBtnBottomY > (mapTopY - 10.0))
        {
            float shiftUp = (float)Math.Round((mapTopY - 10.0) - prevBtnBottomY);
            PrevMediaBtn.Translation = new Vector3(0f, Math.Max(-220f, shiftUp), 0f);
        }
        else if (PrevMediaBtn.Translation.Y != 0f)
        {
            PrevMediaBtn.Translation = Vector3.Zero;
        }
    }
}
