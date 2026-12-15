using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace Mika;

static class Motion
{
    static readonly UISettings Settings = new();
    static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(160);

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
        var exit = compositor.CreateScalarKeyFrameAnimation();
        exit.Target = "Opacity";
        exit.Duration = Duration;
        exit.InsertExpressionKeyFrame(0, "this.StartingValue");
        exit.InsertKeyFrame(1, 0, ease);
        foreach (var element in elements)
        {
            ElementCompositionPreview.SetImplicitShowAnimation(element, enter);
            ElementCompositionPreview.SetImplicitHideAnimation(element, exit);
        }
    }

    // Keep WinUI's control templates, keyboard handling, focus rings and theme resources.
    public static void SmoothChrome(FrameworkElement root)
    {
        if (!Settings.AnimationsEnabled) return;
        if (root is Panel panel) panel.BackgroundTransition = new BrushTransition { Duration = Duration };
        if (root is Border border) border.BackgroundTransition = new BrushTransition { Duration = Duration };
        if (root is ContentPresenter presenter) presenter.BackgroundTransition = new BrushTransition { Duration = Duration };
        if (root is ListViewBase or ScrollViewer or TextBox) return;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            if (VisualTreeHelper.GetChild(root, i) is FrameworkElement child) SmoothChrome(child);
    }

    public static MenuFlyout Menu()
    {
        var menu = new MenuFlyout();
        void Prepare(IEnumerable<MenuFlyoutItemBase> items)
        {
            foreach (var item in items)
            {
                item.Loaded -= OnLoaded;
                item.Loaded += OnLoaded;
                if (item is MenuFlyoutSubItem sub) Prepare(sub.Items);
            }
        }
        static void OnLoaded(object sender, RoutedEventArgs args) => SmoothChrome((FrameworkElement)sender);
        menu.Opening += (_, _) => Prepare(menu.Items);
        return menu;
    }
}
