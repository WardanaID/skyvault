using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace SkyVault.App.Helpers;

public static class CompositionMotionHelper
{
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
}
