using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay
{
    // MediaTransportControls visibility & dynamic clearance tracking
    private FrameworkElement? _hookedTransportRoot;
    private VisualStateGroup? _transportVisibilityGroup;
    private FrameworkElement? _transportVisibilityBorder;
    private FrameworkElement? _transportControlPanelGrid;
    private long _opacityCallbackToken;
    private long _visibilityCallbackToken;
    private bool? _transportVisibleByState;
    private bool _isTransportStateTransitioning;

    private void EnsureTransportControlsHooked()
    {
        if (!_isComponentInitialized ||
            VideoPlayer is null ||
            VideoPlayer.Visibility != Visibility.Visible ||
            VideoPlayer.TransportControls is not { } tc)
        {
            return;
        }

        if (VisualTreeHelper.GetChildrenCount(tc) == 0)
        {
            return;
        }

        if (VisualTreeHelper.GetChild(tc, 0) is not FrameworkElement tcRoot)
        {
            return;
        }

        if (ReferenceEquals(_hookedTransportRoot, tcRoot))
        {
            return;
        }

        UnhookTransportControls();
        _hookedTransportRoot = tcRoot;

        _transportVisibilityGroup = FindVisualStateGroupRecursive(tcRoot, "ControlPanelVisibilityStates");
        if (_transportVisibilityGroup is not null)
        {
            _transportVisibilityGroup.CurrentStateChanging += OnTransportVisibilityStateChanging;
            _transportVisibilityGroup.CurrentStateChanged += OnTransportVisibilityStateChanged;

            string? curName = _transportVisibilityGroup.CurrentState?.Name;
            if (!string.IsNullOrEmpty(curName))
            {
                _transportVisibleByState = !string.Equals(curName, "ControlPanelFadeOut", StringComparison.Ordinal);
            }
        }

        _transportVisibilityBorder = FindDescendantByName(tcRoot, "ControlPanel_ControlPanelVisibilityStates_Border");
        _transportControlPanelGrid = FindDescendantByName(tcRoot, "ControlPanelGrid") ?? _transportVisibilityBorder;

        if (_transportVisibilityBorder is not null)
        {
            _opacityCallbackToken = _transportVisibilityBorder.RegisterPropertyChangedCallback(
                UIElement.OpacityProperty,
                OnTransportBorderPropertyChanged);
            _visibilityCallbackToken = _transportVisibilityBorder.RegisterPropertyChangedCallback(
                UIElement.VisibilityProperty,
                OnTransportBorderPropertyChanged);
        }

        if (_transportControlPanelGrid is not null)
        {
            _transportControlPanelGrid.SizeChanged += OnTransportControlPanelSizeChanged;
        }
    }

    private void UnhookTransportControls()
    {
        if (_transportVisibilityGroup is not null)
        {
            _transportVisibilityGroup.CurrentStateChanging -= OnTransportVisibilityStateChanging;
            _transportVisibilityGroup.CurrentStateChanged -= OnTransportVisibilityStateChanged;
            _transportVisibilityGroup = null;
        }

        if (_transportVisibilityBorder is not null)
        {
            if (_opacityCallbackToken != 0)
            {
                _transportVisibilityBorder.UnregisterPropertyChangedCallback(UIElement.OpacityProperty, _opacityCallbackToken);
                _opacityCallbackToken = 0;
            }
            if (_visibilityCallbackToken != 0)
            {
                _transportVisibilityBorder.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _visibilityCallbackToken);
                _visibilityCallbackToken = 0;
            }
            _transportVisibilityBorder = null;
        }

        if (_transportControlPanelGrid is not null)
        {
            _transportControlPanelGrid.SizeChanged -= OnTransportControlPanelSizeChanged;
            _transportControlPanelGrid = null;
        }

        _hookedTransportRoot = null;
    }

    private void OnTransportVisibilityStateChanging(object sender, VisualStateChangedEventArgs e)
    {
        string? nextState = e.NewState?.Name;
        if (!string.IsNullOrEmpty(nextState))
        {
            _isTransportStateTransitioning = true;
            _transportVisibleByState = !string.Equals(nextState, "ControlPanelFadeOut", StringComparison.Ordinal);
            UpdateTelemetryVerticalOffset();
        }
    }

    private void OnTransportVisibilityStateChanged(object sender, VisualStateChangedEventArgs e)
    {
        _isTransportStateTransitioning = false;
        string? curState = e.NewState?.Name ?? _transportVisibilityGroup?.CurrentState?.Name;
        if (!string.IsNullOrEmpty(curState))
        {
            _transportVisibleByState = !string.Equals(curState, "ControlPanelFadeOut", StringComparison.Ordinal);
        }
        UpdateTelemetryVerticalOffset();
    }

    private void OnTransportBorderPropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        UpdateTelemetryVerticalOffset();
    }

    private void OnTransportControlPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTelemetryVerticalOffset();
    }

    private bool IsMediaTransportBarCurrentlyVisible()
    {
        if (!_isComponentInitialized ||
            VideoPlayer is null ||
            VideoPlayer.Visibility != Visibility.Visible ||
            !VideoPlayer.AreTransportControlsEnabled)
        {
            return false;
        }

        if (_isTransportStateTransitioning && _transportVisibleByState.HasValue)
        {
            return _transportVisibleByState.Value;
        }

        if (_transportVisibilityGroup?.CurrentState?.Name is { Length: > 0 } stateName)
        {
            return !string.Equals(stateName, "ControlPanelFadeOut", StringComparison.Ordinal);
        }

        if (_transportVisibleByState.HasValue)
        {
            // Also cross-check border opacity if template already faded out before group hook
            if (_transportVisibilityBorder is not null &&
                (_transportVisibilityBorder.Visibility != Visibility.Visible || _transportVisibilityBorder.Opacity < 0.05))
            {
                return false;
            }
            return _transportVisibleByState.Value;
        }

        if (_transportVisibilityBorder is not null)
        {
            return _transportVisibilityBorder.Visibility == Visibility.Visible &&
                   _transportVisibilityBorder.Opacity >= 0.05;
        }

        return true;
    }

    private double MeasureTransportBarOccupiedBottomHeight()
    {
        if (MediaStageContainer is null) return DefaultTransportBarClearance;
        double stageH = MediaStageContainer.ActualHeight;
        if (_transportControlPanelGrid is not null && _transportControlPanelGrid.ActualHeight > 20.0 && stageH > 80.0)
        {
            try
            {
                Point topPt = _transportControlPanelGrid
                    .TransformToVisual(MediaStageContainer)
                    .TransformPoint(new Point(0, 0));
                double occupiedFromBottom = stageH - topPt.Y;
                if (occupiedFromBottom >= _transportControlPanelGrid.ActualHeight && occupiedFromBottom <= 260.0)
                {
                    return occupiedFromBottom;
                }
            }
            catch
            {
            }

            return _transportControlPanelGrid.ActualHeight + 20.0;
        }

        return DefaultTransportBarClearance;
    }

    private static VisualStateGroup? FindVisualStateGroupRecursive(DependencyObject root, string groupName)
    {
        if (root is FrameworkElement fe)
        {
            var groups = VisualStateManager.GetVisualStateGroups(fe);
            if (groups is not null)
            {
                foreach (var g in groups)
                {
                    if (string.Equals(g.Name, groupName, StringComparison.Ordinal))
                    {
                        return g;
                    }
                }
            }
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            var found = FindVisualStateGroupRecursive(child, groupName);
            if (found is not null) return found;
        }

        return null;
    }

    private static FrameworkElement? FindDescendantByName(DependencyObject root, string targetName)
    {
        if (root is FrameworkElement fe && string.Equals(fe.Name, targetName, StringComparison.Ordinal))
        {
            return fe;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            var found = FindDescendantByName(child, targetName);
            if (found is not null) return found;
        }

        return null;
    }
}
