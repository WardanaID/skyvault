using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SkyVault.App.Helpers;
using Windows.Media.Playback;
using Windows.System;

namespace SkyVault.App.Views;

public sealed partial class MediaViewerOverlay
{
    private async void OnPreviousMediaClicked(object sender, RoutedEventArgs e) => await StepMediaAsync(-1);
    private async void OnNextMediaClicked(object sender, RoutedEventArgs e) => await StepMediaAsync(+1);

    private async Task StepMediaAsync(int delta)
    {
        int nextIdx = _currentIndex + delta;
        if (nextIdx < 0 || nextIdx >= _playlist.Count) return;

        _currentIndex = nextIdx;
        var nextItem = _playlist[_currentIndex];

        // Capture current media preview for the outgoing slide layer before loading next poster
        var outgoingSource = StillPreviewImage.Source;
        if (outgoingSource is not null)
        {
            OutgoingTransitionImage.Source = outgoingSource;
            OutgoingTransitionImage.Visibility = Visibility.Visible;
        }
        else
        {
            OutgoingTransitionImage.Visibility = Visibility.Collapsed;
        }

        PrepareImmediatePreviewPoster(nextItem);
        CompositionMotionHelper.AnimateMediaSlideTransition(
            ActiveMediaContentGrid,
            OutgoingTransitionImage,
            isNext: delta > 0,
            viewportWidth: MediaViewportClipGrid.ActualWidth);

        await BindItemAndStartMediaAsync(nextItem, delayVideoDecodeMs: 220);
    }

    private async void OnOverlayKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isTopTagFlyoutOpen || IsTextInputFocused(e.OriginalSource))
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Left:
                e.Handled = true;
                await StepMediaAsync(-1);
                break;
            case VirtualKey.Right:
                e.Handled = true;
                await StepMediaAsync(+1);
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                await CloseSmoothlyAsync();
                break;
            case VirtualKey.Space:
                if (VideoPlayer.Visibility == Visibility.Visible && VideoPlayer.MediaPlayer is { } mp)
                {
                    e.Handled = true;
                    if (mp.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                        mp.Pause();
                    else
                        mp.Play();
                }
                break;
        }
    }

    private bool IsTextInputFocused(object? originalSource)
    {
        if (originalSource is TextBox or AutoSuggestBox or PasswordBox or RichEditBox)
        {
            return true;
        }

        if (XamlRoot is not null &&
            FocusManager.GetFocusedElement(XamlRoot) is TextBox or AutoSuggestBox or PasswordBox or RichEditBox)
        {
            return true;
        }

        return false;
    }
}
