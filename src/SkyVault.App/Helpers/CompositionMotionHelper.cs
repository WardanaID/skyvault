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

    private sealed class MediaSlideState
    {
        public int Version;
    }

    private static readonly ConditionalWeakTable<UIElement, FloatingAnimState> FloatingStates = new();
    private static readonly ConditionalWeakTable<UIElement, MediaSlideState> MediaSlideStates = new();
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
    /// Smoothly slides the outgoing media out and glides the incoming media in on the GPU compositor.
    /// Safely cancels any in-flight transition if the user steps rapidly between items.
    /// </summary>
    public static async void AnimateMediaSlideTransition(
        UIElement incomingLayer,
        UIElement outgoingLayer,
        bool isNext,
        double viewportWidth,
        int durationMs = 280)
    {
        var state = MediaSlideStates.GetOrCreateValue(incomingLayer);
        int myVersion = ++state.Version;

        float slideDistance = viewportWidth > 100.0
            ? (float)Math.Clamp(viewportWidth * 0.42, 160.0, 460.0)
            : 260f;
        float incomingStartX = isNext ? slideDistance : -slideDistance;
        float outgoingEndX = isNext ? -(slideDistance * 0.65f) : (slideDistance * 0.65f);

        ElementCompositionPreview.SetIsTranslationEnabled(incomingLayer, true);
        var inVisual = ElementCompositionPreview.GetElementVisual(incomingLayer);
        UpdateVisualCenterPoint(incomingLayer, inVisual);
        var compositor = inVisual.Compositor;

        var slideEase = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.22f, 1.0f),
            new Vector2(0.36f, 1.0f));
        var fadeInEase = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.16f, 1.0f),
            new Vector2(0.30f, 1.0f));

        inVisual.StopAnimation("Translation");
        inVisual.StopAnimation("Scale");
        inVisual.StopAnimation("Opacity");

        var inTrans = compositor.CreateVector3KeyFrameAnimation();
        inTrans.InsertKeyFrame(0.0f, new Vector3(incomingStartX, 0f, 0f));
        inTrans.InsertKeyFrame(1.0f, Vector3.Zero, slideEase);
        inTrans.Duration = TimeSpan.FromMilliseconds(durationMs);

        var inScale = compositor.CreateVector3KeyFrameAnimation();
        inScale.InsertKeyFrame(0.0f, new Vector3(0.975f, 0.975f, 1.0f));
        inScale.InsertKeyFrame(1.0f, Vector3.One, slideEase);
        inScale.Duration = TimeSpan.FromMilliseconds(durationMs);

        var inFade = compositor.CreateScalarKeyFrameAnimation();
        inFade.InsertKeyFrame(0.0f, 0.0f);
        inFade.InsertKeyFrame(1.0f, 1.0f, fadeInEase);
        inFade.Duration = TimeSpan.FromMilliseconds(Math.Max(140, durationMs - 60));

        inVisual.StartAnimation("Translation", inTrans);
        inVisual.StartAnimation("Scale", inScale);
        inVisual.StartAnimation("Opacity", inFade);

        bool animateOutgoing = outgoingLayer.Visibility == Visibility.Visible;
        if (animateOutgoing)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(outgoingLayer, true);
            var outVisual = ElementCompositionPreview.GetElementVisual(outgoingLayer);
            UpdateVisualCenterPoint(outgoingLayer, outVisual);

            var fadeOutEase = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.25f, 0.1f),
                new Vector2(0.25f, 1.0f));

            outVisual.StopAnimation("Translation");
            outVisual.StopAnimation("Scale");
            outVisual.StopAnimation("Opacity");

            int outMoveMs = Math.Max(180, durationMs - 30);
            int outFadeMs = Math.Max(140, durationMs - 80);

            var outTrans = compositor.CreateVector3KeyFrameAnimation();
            outTrans.InsertKeyFrame(0.0f, Vector3.Zero);
            outTrans.InsertKeyFrame(1.0f, new Vector3(outgoingEndX, 0f, 0f), slideEase);
            outTrans.Duration = TimeSpan.FromMilliseconds(outMoveMs);

            var outScale = compositor.CreateVector3KeyFrameAnimation();
            outScale.InsertKeyFrame(0.0f, Vector3.One);
            outScale.InsertKeyFrame(1.0f, new Vector3(0.96f, 0.96f, 1.0f), slideEase);
            outScale.Duration = TimeSpan.FromMilliseconds(outMoveMs);

            var outFade = compositor.CreateScalarKeyFrameAnimation();
            outFade.InsertKeyFrame(0.0f, 1.0f);
            outFade.InsertKeyFrame(1.0f, 0.0f, fadeOutEase);
            outFade.Duration = TimeSpan.FromMilliseconds(outFadeMs);

            outVisual.StartAnimation("Translation", outTrans);
            outVisual.StartAnimation("Scale", outScale);
            outVisual.StartAnimation("Opacity", outFade);

            await Task.Delay(durationMs);
            if (state.Version != myVersion)
            {
                return;
            }

            outgoingLayer.Visibility = Visibility.Collapsed;
            if (outgoingLayer is Microsoft.UI.Xaml.Controls.Image outImage)
            {
                outImage.Source = null;
            }

            outVisual.StopAnimation("Translation");
            outVisual.StopAnimation("Scale");
            outVisual.StopAnimation("Opacity");
            outVisual.Opacity = 1.0f;
            outVisual.Scale = Vector3.One;
            outVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    public static void ResetMediaSlideTransition(UIElement incomingLayer, UIElement outgoingLayer)
    {
        var state = MediaSlideStates.GetOrCreateValue(incomingLayer);
        state.Version++;

        ElementCompositionPreview.SetIsTranslationEnabled(incomingLayer, true);
        var inVisual = ElementCompositionPreview.GetElementVisual(incomingLayer);
        inVisual.StopAnimation("Translation");
        inVisual.StopAnimation("Scale");
        inVisual.StopAnimation("Opacity");
        inVisual.Opacity = 1.0f;
        inVisual.Scale = Vector3.One;
        inVisual.Properties.InsertVector3("Translation", Vector3.Zero);

        outgoingLayer.Visibility = Visibility.Collapsed;
        if (outgoingLayer is Microsoft.UI.Xaml.Controls.Image outImage)
        {
            outImage.Source = null;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(outgoingLayer, true);
        var outVisual = ElementCompositionPreview.GetElementVisual(outgoingLayer);
        outVisual.StopAnimation("Translation");
        outVisual.StopAnimation("Scale");
        outVisual.StopAnimation("Opacity");
        outVisual.Opacity = 1.0f;
        outVisual.Scale = Vector3.One;
        outVisual.Properties.InsertVector3("Translation", Vector3.Zero);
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
