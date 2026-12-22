using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MouseLens.App.Infrastructure;

/// <summary>
/// Exposes "the thumb is being held" as a bindable attached property on every Slider
/// (bind with Mode=OneWayToSource). Lets a view-model defer a hardware write until release.
/// </summary>
public static class SliderDrag
{
    public static readonly DependencyProperty IsDraggingProperty = DependencyProperty.RegisterAttached(
        "IsDragging", typeof(bool), typeof(SliderDrag), new FrameworkPropertyMetadata(false));

    public static bool GetIsDragging(DependencyObject d) => (bool)d.GetValue(IsDraggingProperty);
    public static void SetIsDragging(DependencyObject d, bool v) => d.SetValue(IsDraggingProperty, v);

    static SliderDrag()
    {
        EventManager.RegisterClassHandler(typeof(Slider), Thumb.DragStartedEvent,
            new DragStartedEventHandler((s, _) => ((Slider)s).SetCurrentValue(IsDraggingProperty, true)), handledEventsToo: true);
        EventManager.RegisterClassHandler(typeof(Slider), Thumb.DragCompletedEvent,
            new DragCompletedEventHandler((s, _) => ((Slider)s).SetCurrentValue(IsDraggingProperty, false)), handledEventsToo: true);
    }

    /// <summary>Forces the static constructor (class handlers) to run before any Slider is created.</summary>
    public static void Initialize() { }
}
