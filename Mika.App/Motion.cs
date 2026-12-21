using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace Mika;

static class Motion
{
    static readonly UISettings Settings = new();
    static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(110);

    // Only animate a breakpoint change. Continuous resizing stays tied to the pointer.
    public static void Reflow(UIElement element, float x, float y, int delayMs = 0)
    {
        if (!Settings.AnimationsEnabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
        slide.Duration = Duration;
        if (delayMs > 0)
        {
            slide.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            slide.DelayBehavior = Microsoft.UI.Composition.AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        slide.InsertKeyFrame(0, new(x, y, 0));
        slide.InsertKeyFrame(1, System.Numerics.Vector3.Zero,
            visual.Compositor.CreateCubicBezierEasingFunction(new(.2f, 0), new(.25f, 1)));
        visual.StartAnimation("Translation", slide);
    }

    // Visibility changes and removal keep their outgoing visual on the compositor.
    // No layout animation, timers or per-frame work on the UI thread.
    public static void Fades(params UIElement[] elements)
    {
        if (!Settings.AnimationsEnabled || elements.Length == 0) return;
        var compositor = ElementCompositionPreview.GetElementVisual(elements[0]).Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(.2f, 0), new(.25f, 1));
        var enter = compositor.CreateScalarKeyFrameAnimation();
        enter.Target = "Opacity";
        enter.Duration = Duration;
        enter.InsertKeyFrame(0, 0);
        enter.InsertKeyFrame(1, 1, ease);
        // A pending implicit hide can retain a collapsed subtree during Window.Close
        // and crash Microsoft.UI.Xaml on teardown. Only animate entry.
        foreach (var element in elements)
            ElementCompositionPreview.SetImplicitShowAnimation(element, enter);
    }

    public static MenuFlyout Menu() => new();
}
