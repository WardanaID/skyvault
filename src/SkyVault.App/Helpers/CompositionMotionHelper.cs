using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace SkyVault.App.Helpers;

public static class CompositionMotionHelper
{
    private sealed class FloatingAnimState
    {
        public int Version;
        public bool IsShowing;
    }

    private static readonly ConditionalWeakTable<UIElement, FloatingAnimState> FloatingStates = new();
    public static void AnimateCardScale(UIElement element, float targetScale)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (element is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
        {
            visual.CenterPoint = new Vector3((float)(fe.ActualWidth / 2.0), (float)(fe.ActualHeight / 2.0), 0f);
        }

        var compositor = visual.Compositor;
        var scaleAnim = compositor.CreateSpringVector3Animation();
        scaleAnim.Target = "Scale";
        scaleAnim.FinalValue = new Vector3(targetScale, targetScale, 1.0f);
        scaleAnim.DampingRatio = 0.78f;
        scaleAnim.Period = TimeSpan.FromMilliseconds(35);
        visual.StartAnimation("Scale", scaleAnim);
    }

    public static void AnimateSlideEntrance(UIElement element, float fromOffsetY = -20f, int durationMs = 240)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;

        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));

        var transAnim = compositor.CreateVector3KeyFrameAnimation();
        transAnim.InsertKeyFrame(0.0f, new Vector3(0f, fromOffsetY, 0f));
        transAnim.InsertKeyFrame(1.0f, Vector3.Zero, ease);
        transAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

        var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
        fadeAnim.InsertKeyFrame(0.0f, 0.0f);
        fadeAnim.InsertKeyFrame(1.0f, 1.0f, ease);
        fadeAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

        visual.StartAnimation("Translation", transAnim);
        visual.StartAnimation("Opacity", fadeAnim);
    }

    public static void AnimateOverlayOpen(UIElement overlayRoot, UIElement stageContainer)
    {
        var rootVisual = ElementCompositionPreview.GetElementVisual(overlayRoot);
        var stageVisual = ElementCompositionPreview.GetElementVisual(stageContainer);
        var compositor = rootVisual.Compositor;

        if (stageContainer is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
        {
            stageVisual.CenterPoint = new Vector3((float)(fe.ActualWidth / 2.0), (float)(fe.ActualHeight / 2.0), 0f);
        }
        else
        {
            stageVisual.CenterPoint = new Vector3(600f, 360f, 0f);
        }

        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));

        var fadeIn = compositor.CreateScalarKeyFrameAnimation();
        fadeIn.InsertKeyFrame(0.0f, 0.0f);
        fadeIn.InsertKeyFrame(1.0f, 1.0f, easeOut);
        fadeIn.Duration = TimeSpan.FromMilliseconds(190);

        var zoomIn = compositor.CreateVector3KeyFrameAnimation();
        zoomIn.InsertKeyFrame(0.0f, new Vector3(0.92f, 0.92f, 1.0f));
        zoomIn.InsertKeyFrame(1.0f, Vector3.One, easeOut);
        zoomIn.Duration = TimeSpan.FromMilliseconds(220);

        rootVisual.StartAnimation("Opacity", fadeIn);
        stageVisual.StartAnimation("Scale", zoomIn);
    }

    public static async Task AnimateOverlayCloseAsync(UIElement overlayRoot, UIElement stageContainer)
    {
        var rootVisual = ElementCompositionPreview.GetElementVisual(overlayRoot);
        var stageVisual = ElementCompositionPreview.GetElementVisual(stageContainer);
        var compositor = rootVisual.Compositor;

        if (stageContainer is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
        {
            stageVisual.CenterPoint = new Vector3((float)(fe.ActualWidth / 2.0), (float)(fe.ActualHeight / 2.0), 0f);
        }

        var easeIn = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0.0f), new Vector2(1.0f, 1.0f));

        var fadeOut = compositor.CreateScalarKeyFrameAnimation();
        fadeOut.InsertKeyFrame(0.0f, 1.0f);
        fadeOut.InsertKeyFrame(1.0f, 0.0f, easeIn);
        fadeOut.Duration = TimeSpan.FromMilliseconds(155);

        var zoomOut = compositor.CreateVector3KeyFrameAnimation();
        zoomOut.InsertKeyFrame(0.0f, Vector3.One);
        zoomOut.InsertKeyFrame(1.0f, new Vector3(0.93f, 0.93f, 1.0f), easeIn);
        zoomOut.Duration = TimeSpan.FromMilliseconds(155);

        rootVisual.StartAnimation("Opacity", fadeOut);
        stageVisual.StartAnimation("Scale", zoomOut);

        await Task.Delay(155);
        rootVisual.Opacity = 1.0f;
        stageVisual.Scale = Vector3.One;
    }

    public static void AnimateHorizontalMediaStep(UIElement stageContainer, bool isNext)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(stageContainer, true);
        var visual = ElementCompositionPreview.GetElementVisual(stageContainer);
        var compositor = visual.Compositor;

        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));

        float startX = isNext ? 34f : -34f;
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0.0f, new Vector3(startX, 0f, 0f));
        slide.InsertKeyFrame(1.0f, Vector3.Zero, ease);
        slide.Duration = TimeSpan.FromMilliseconds(180);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0.0f, 0.35f);
        fade.InsertKeyFrame(1.0f, 1.0f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(180);

        visual.StartAnimation("Translation", slide);
        visual.StartAnimation("Opacity", fade);
    }

    /// <summary>
    /// Smoothly animates a floating pill or HUD notification card in and out on the GPU compositor,
    /// safely cancelling any in-flight hide animation if re-shown mid-transition.
    /// </summary>
    public static async void SetFloatingVisibleAnimated(
        UIElement element,
        bool shouldShow,
        float offsetX = 0f,
        float offsetY = 20f,
        float hiddenScale = 0.96f,
        int enterDurationMs = 230,
        int exitDurationMs = 165)
    {
        var state = FloatingStates.GetOrCreateValue(element);

        if (shouldShow)
        {
            if (element.Visibility == Visibility.Visible && state.IsShowing)
            {
                return;
            }

            int myVersion = ++state.Version;
            state.IsShowing = true;

            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            element.IsHitTestVisible = true;
            element.Visibility = Visibility.Visible;

            var visual = ElementCompositionPreview.GetElementVisual(element);
            UpdateVisualCenterPoint(element, visual);
            var compositor = visual.Compositor;

            var easeOut = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1.0f),
                new Vector2(0.30f, 1.0f));

            var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(0.0f, new Vector3(offsetX, offsetY, 0f));
            transAnim.InsertKeyFrame(1.0f, Vector3.Zero, easeOut);
            transAnim.Duration = TimeSpan.FromMilliseconds(enterDurationMs);

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0.0f, new Vector3(hiddenScale, hiddenScale, 1.0f));
            scaleAnim.InsertKeyFrame(1.0f, Vector3.One, easeOut);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(enterDurationMs);

            var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
            fadeAnim.InsertKeyFrame(0.0f, 0.0f);
            fadeAnim.InsertKeyFrame(1.0f, 1.0f, easeOut);
            fadeAnim.Duration = TimeSpan.FromMilliseconds(Math.Max(120, enterDurationMs - 30));

            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", fadeAnim);
            _ = myVersion;
        }
        else
        {
            if (element.Visibility == Visibility.Collapsed || !state.IsShowing)
            {
                state.IsShowing = false;
                return;
            }

            int myVersion = ++state.Version;
            state.IsShowing = false;
            element.IsHitTestVisible = false;

            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            UpdateVisualCenterPoint(element, visual);
            var compositor = visual.Compositor;

            var easeIn = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.40f, 0.0f),
                new Vector2(1.0f, 1.0f));

            var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(1.0f, new Vector3(offsetX * 0.75f, offsetY * 0.8f, 0f), easeIn);
            transAnim.Duration = TimeSpan.FromMilliseconds(exitDurationMs);

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(1.0f, new Vector3(hiddenScale, hiddenScale, 1.0f), easeIn);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(exitDurationMs);

            var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
            fadeAnim.InsertKeyFrame(1.0f, 0.0f, easeIn);
            fadeAnim.Duration = TimeSpan.FromMilliseconds(exitDurationMs);

            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", fadeAnim);

            await Task.Delay(exitDurationMs);
            if (state.Version != myVersion || state.IsShowing)
            {
                return;
            }

            element.Visibility = Visibility.Collapsed;
            element.IsHitTestVisible = true;
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Opacity = 1.0f;
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    public static void SyncFloatingImmediate(UIElement element, bool isVisible)
    {
        var state = FloatingStates.GetOrCreateValue(element);
        state.Version++;
        state.IsShowing = isVisible;
        element.IsHitTestVisible = isVisible;
        element.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;

        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Translation");
        visual.StopAnimation("Scale");
        visual.StopAnimation("Opacity");
        visual.Opacity = 1.0f;
        visual.Scale = Vector3.One;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    private static void UpdateVisualCenterPoint(UIElement element, Microsoft.UI.Composition.Visual visual)
    {
        if (element is FrameworkElement fe)
        {
            double w = fe.ActualWidth > 0
                ? fe.ActualWidth
                : (!double.IsNaN(fe.Width) && fe.Width > 0 ? fe.Width : 320.0);
            double h = fe.ActualHeight > 0
                ? fe.ActualHeight
                : (!double.IsNaN(fe.Height) && fe.Height > 0 ? fe.Height : 56.0);
            visual.CenterPoint = new Vector3((float)(w / 2.0), (float)(h / 2.0), 0f);
        }
    }
}
