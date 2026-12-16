using Microsoft.UI.Xaml;
using SkyVault.App.Controls;
using SkyVault.App.Helpers;
using SkyVault.Core.Models;

namespace SkyVault.App.Views;

public sealed partial class TimelinePage
{
    // Lightweight single-card active hover frame cycler (0 idle CPU/RAM when not hovering a video card)
    private readonly DispatcherTimer _hoverFrameTimer;
    private UnifiedFootageItem? _hoveredItem;
    private CancellationTokenSource? _hoverCts;
    private string[]? _activeHoverFrames;
    private int _hoverFrameIndex;

    private async void OnCardPointerEntered(object? sender, FootageCardEventArgs e)
    {
        CompositionMotionHelper.AnimateCardScale(e.CardElement, 1.022f);

        if (e.Item.IsVideo)
        {
            await StartHoverPreviewAsync(e.Item);
        }
    }

    private void OnCardPointerExited(object? sender, FootageCardEventArgs e)
    {
        CompositionMotionHelper.AnimateCardScale(e.CardElement, 1.0f);

        if (ReferenceEquals(_hoveredItem, e.Item))
        {
            StopActiveHoverPreview();
        }
    }

    private async Task StartHoverPreviewAsync(UnifiedFootageItem item)
    {
        StopActiveHoverPreview();
        _hoveredItem = item;

        var cts = new CancellationTokenSource();
        _hoverCts = cts;
        var ct = cts.Token;

        try
        {
            // 180ms debounce: fast mouse movements / scrolling trigger ZERO disk or network activity
            await Task.Delay(180, ct);

            string[]? frames = ViewModel.HoverPreview.TryGetCachedFrames(item);
            if (frames is null)
            {
                var cloudAcc = ViewModel.Accounts.FirstOrDefault(a => a.AccountId == item.CloudAccountId)
                               ?? ViewModel.Accounts.FirstOrDefault(a => string.Equals(a.Email, item.CloudAccountEmail, StringComparison.OrdinalIgnoreCase))
                               ?? ViewModel.ActiveTargetAccount;

                frames = await Task.Run(
                    () => ViewModel.HoverPreview.GetOrGenerateHoverFramesAsync(item, ViewModel.CloudStreams, cloudAcc, ct),
                    ct);
            }

            if (ct.IsCancellationRequested || !ReferenceEquals(_hoveredItem, item) || frames is not { Length: > 0 })
            {
                return;
            }

            // If static poster thumbnail was still missing, permanently populate it from hover frame!
            if (string.IsNullOrWhiteSpace(item.ThumbnailPath))
            {
                string bestPoster = frames.Length > 1 ? frames[1] : frames[0];
                item.ThumbnailPath = bestPoster;
                if (!string.IsNullOrWhiteSpace(item.CloudFileId))
                {
                    _ = Task.Run(() => ViewModel.Database.UpdateCloudFileThumbnailPathAsync(item.CloudFileId!, bestPoster));
                }
            }

            _activeHoverFrames = frames;
            _hoverFrameIndex = 0;
            ApplyCurrentHoverFrame();
            _hoverFrameTimer.Start();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void OnHoverFrameTimerTick(object? sender, object e)
    {
        if (_hoveredItem is null || _activeHoverFrames is not { Length: > 0 })
        {
            StopActiveHoverPreview();
            return;
        }

        _hoverFrameIndex = (_hoverFrameIndex + 1) % _activeHoverFrames.Length;
        ApplyCurrentHoverFrame();
    }

    private void ApplyCurrentHoverFrame()
    {
        if (_hoveredItem is null || _activeHoverFrames is not { Length: > 0 }) return;
        _hoveredItem.ActiveHoverFramePath = _activeHoverFrames[_hoverFrameIndex];
        _hoveredItem.HoverScrubPercent = ((_hoverFrameIndex + 1) * 100.0) / _activeHoverFrames.Length;
    }

    private void StopActiveHoverPreview()
    {
        _hoverFrameTimer?.Stop();

        var prevCts = Interlocked.Exchange(ref _hoverCts, null);
        prevCts?.Cancel();
        prevCts?.Dispose();

        if (_hoveredItem is not null)
        {
            _hoveredItem.ActiveHoverFramePath = null;
            _hoveredItem.HoverScrubPercent = 0;
            _hoveredItem = null;
        }
        _activeHoverFrames = null;
        _hoverFrameIndex = 0;
    }
}
