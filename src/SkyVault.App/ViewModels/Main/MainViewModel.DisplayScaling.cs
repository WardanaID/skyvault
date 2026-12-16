using CommunityToolkit.Mvvm.ComponentModel;
using SkyVault.Core.Models;
using SkyVault.Core.Services;

namespace SkyVault.App.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _scaleSaveDebounceCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UiScaleDisplayText))]
    [NotifyPropertyChangedFor(nameof(CanDecreaseUiScale))]
    [NotifyPropertyChangedFor(nameof(CanIncreaseUiScale))]
    [NotifyPropertyChangedFor(nameof(IsDisplayScalingCustom))]
    private int _uiScalePercent = UiScalingPolicy.DefaultUiScalePercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextScaleDisplayText))]
    [NotifyPropertyChangedFor(nameof(CanDecreaseTextScale))]
    [NotifyPropertyChangedFor(nameof(CanIncreaseTextScale))]
    [NotifyPropertyChangedFor(nameof(IsDisplayScalingCustom))]
    private int _textScalePercent = UiScalingPolicy.DefaultTextScalePercent;

    public string UiScaleDisplayText => $"{UiScalePercent}%";
    public string TextScaleDisplayText => $"{TextScalePercent}%";
    public bool CanDecreaseUiScale => UiScalingPolicy.CanDecreaseUiScale(UiScalePercent);
    public bool CanIncreaseUiScale => UiScalingPolicy.CanIncreaseUiScale(UiScalePercent);
    public bool CanDecreaseTextScale => UiScalingPolicy.CanDecreaseTextScale(TextScalePercent);
    public bool CanIncreaseTextScale => UiScalingPolicy.CanIncreaseTextScale(TextScalePercent);
    public bool IsDisplayScalingCustom =>
        UiScalePercent != UiScalingPolicy.DefaultUiScalePercent ||
        TextScalePercent != UiScalingPolicy.DefaultTextScalePercent;

    private void ApplyLoadedDisplayScalingOnUi(AppSettingsModel loadedSettings)
    {
        int normUi = UiScalingPolicy.NormalizeUiScalePercent(loadedSettings.UiScalePercent);
        int normText = UiScalingPolicy.NormalizeTextScalePercent(loadedSettings.TextScalePercent);
        loadedSettings.UiScalePercent = normUi;
        loadedSettings.TextScalePercent = normText;

        UiScalePercent = normUi;
        TextScalePercent = normText;
        TimelineCardHeight = UiScalingPolicy.ComputeTimelineCardHeight(normText);

        App.MainAppWindow?.ApplyDisplayScaling(normUi, normText);
    }

    public async Task SetUiScalePercentAsync(int rawPercent, bool showToast = false)
    {
        int normalized = UiScalingPolicy.NormalizeUiScalePercent(rawPercent);
        if (normalized == UiScalePercent && Settings.UiScalePercent == normalized)
        {
            return;
        }

        Settings.UiScalePercent = normalized;
        UiScalePercent = normalized;
        App.MainAppWindow?.ApplyDisplayScaling(UiScalePercent, TextScalePercent);

        if (showToast)
        {
            RaiseToast(Loc.Format("ToastUiScaleChangedFormat", normalized));
        }

        await Database.SaveSettingsAsync(Settings).ConfigureAwait(false);
    }

    public Task StepUiScaleAsync(int direction, bool showToast = true)
    {
        int next = UiScalingPolicy.StepUiScale(UiScalePercent, direction);
        return SetUiScalePercentAsync(next, showToast);
    }

    public async Task SetTextScalePercentAsync(int rawPercent)
    {
        int normalized = UiScalingPolicy.NormalizeTextScalePercent(rawPercent);
        if (normalized == TextScalePercent && Settings.TextScalePercent == normalized)
        {
            return;
        }

        Settings.TextScalePercent = normalized;
        TextScalePercent = normalized;
        TimelineCardHeight = UiScalingPolicy.ComputeTimelineCardHeight(normalized);
        App.MainAppWindow?.ApplyDisplayScaling(UiScalePercent, TextScalePercent);

        // Debounce rapid slider drags so SQLite writes smoothly without lock contention
        var nextCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _scaleSaveDebounceCts, nextCts);
        prevCts?.Cancel();
        prevCts?.Dispose();
        var ct = nextCts.Token;

        try
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            await Database.SaveSettingsAsync(Settings).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public Task StepTextScaleAsync(int direction)
    {
        int next = UiScalingPolicy.StepTextScale(TextScalePercent, direction);
        return SetTextScalePercentAsync(next);
    }

    public async Task ResetDisplayScalingAsync(bool showToast = false)
    {
        var prevCts = Interlocked.Exchange(ref _scaleSaveDebounceCts, null);
        prevCts?.Cancel();
        prevCts?.Dispose();

        bool changed = UiScalePercent != UiScalingPolicy.DefaultUiScalePercent ||
                       TextScalePercent != UiScalingPolicy.DefaultTextScalePercent;

        Settings.UiScalePercent = UiScalingPolicy.DefaultUiScalePercent;
        Settings.TextScalePercent = UiScalingPolicy.DefaultTextScalePercent;
        UiScalePercent = UiScalingPolicy.DefaultUiScalePercent;
        TextScalePercent = UiScalingPolicy.DefaultTextScalePercent;
        TimelineCardHeight = UiScalingPolicy.ComputeTimelineCardHeight(UiScalingPolicy.DefaultTextScalePercent);

        App.MainAppWindow?.ApplyDisplayScaling(UiScalePercent, TextScalePercent);

        if (showToast && changed)
        {
            RaiseToast(Loc["ToastScaleReset"]);
        }

        await Database.SaveSettingsAsync(Settings).ConfigureAwait(false);
    }
}
