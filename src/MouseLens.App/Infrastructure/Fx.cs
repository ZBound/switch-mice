using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MouseLens.App.Infrastructure;

/// <summary>
/// Declarative motion primitives. Templates/styles only set *targets* (a colour, an offset,
/// a visibility); the behaviour animates from wherever the element currently is, so every
/// transition is interruptible and only touches render-level properties
/// (Brush.Color, Opacity, RenderTransform) — never layout.
/// </summary>
public static class Fx
{
    // ─────────────────────────── Colour transitions ───────────────────────────

    public static readonly DependencyProperty FillProperty = DependencyProperty.RegisterAttached(
        "Fill", typeof(Color?), typeof(Fx), new PropertyMetadata(null, (d, e) => OnColor(d, e, Slot.Fill)));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.RegisterAttached(
        "Stroke", typeof(Color?), typeof(Fx), new PropertyMetadata(null, (d, e) => OnColor(d, e, Slot.Stroke)));

    public static readonly DependencyProperty TextColorProperty = DependencyProperty.RegisterAttached(
        "TextColor", typeof(Color?), typeof(Fx), new PropertyMetadata(null, (d, e) => OnColor(d, e, Slot.Text)));

    public static Color? GetFill(DependencyObject d) => (Color?)d.GetValue(FillProperty);
    public static void SetFill(DependencyObject d, Color? v) => d.SetValue(FillProperty, v);
    public static Color? GetStroke(DependencyObject d) => (Color?)d.GetValue(StrokeProperty);
    public static void SetStroke(DependencyObject d, Color? v) => d.SetValue(StrokeProperty, v);
    public static Color? GetTextColor(DependencyObject d) => (Color?)d.GetValue(TextColorProperty);
    public static void SetTextColor(DependencyObject d, Color? v) => d.SetValue(TextColorProperty, v);

    private enum Slot { Fill, Stroke, Text }

    private static readonly DependencyProperty FillBrushProperty =
        DependencyProperty.RegisterAttached("FillBrush", typeof(SolidColorBrush), typeof(Fx));
    private static readonly DependencyProperty StrokeBrushProperty =
        DependencyProperty.RegisterAttached("StrokeBrush", typeof(SolidColorBrush), typeof(Fx));
    private static readonly DependencyProperty TextBrushProperty =
        DependencyProperty.RegisterAttached("TextBrush", typeof(SolidColorBrush), typeof(Fx));

    private static DependencyProperty? TargetProperty(DependencyObject d, Slot slot) => slot switch
    {
        Slot.Fill => d switch
        {
            Border => Border.BackgroundProperty,
            Panel => Panel.BackgroundProperty,
            Shape => Shape.FillProperty,
            Control => Control.BackgroundProperty,
            _ => null
        },
        Slot.Stroke => d switch
        {
            Border => Border.BorderBrushProperty,
            Shape => Shape.StrokeProperty,
            Control => Control.BorderBrushProperty,
            _ => null
        },
        _ => d switch
        {
            TextBlock => TextBlock.ForegroundProperty,
            Control => Control.ForegroundProperty,
            _ => TextElement.ForegroundProperty
        }
    };

    private static void OnColor(DependencyObject d, DependencyPropertyChangedEventArgs e, Slot slot)
    {
        if (e.NewValue is not Color to) return;
        var target = TargetProperty(d, slot);
        if (target == null) return;

        var store = slot switch { Slot.Fill => FillBrushProperty, Slot.Stroke => StrokeBrushProperty, _ => TextBrushProperty };
        var brush = d.GetValue(store) as SolidColorBrush;
        bool fresh = false;
        if (brush == null || !ReferenceEquals(d.GetValue(target), brush))
        {
            brush = new SolidColorBrush(e.OldValue as Color? ?? to);
            d.SetValue(store, brush);
            // Local value on purpose: a "current value" on an inherited property (TextElement.Foreground)
            // is discarded whenever WPF re-evaluates inheritance, which silently drops the colour.
            // Fx owns these properties on the elements it is applied to.
            d.SetValue(target, brush);
            fresh = e.OldValue == null;
        }

        if (!fresh && d is FrameworkElement { IsLoaded: true, IsVisible: true })
        {
            var anim = new ColorAnimation(to, slot == Slot.Text ? Motion.Base : Motion.Fast) { EasingFunction = Motion.Standard };
            brush.BeginAnimation(SolidColorBrush.ColorProperty, anim, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = to;
        }
    }

    // ─────────────────────────────── Springs ───────────────────────────────

    public static readonly DependencyProperty SpringXProperty = DependencyProperty.RegisterAttached(
        "SpringX", typeof(double), typeof(Fx), new PropertyMetadata(0.0, OnSpringX));

    public static readonly DependencyProperty SpringScaleProperty = DependencyProperty.RegisterAttached(
        "SpringScale", typeof(double), typeof(Fx), new PropertyMetadata(1.0, OnSpringScale));

    public static double GetSpringX(DependencyObject d) => (double)d.GetValue(SpringXProperty);
    public static void SetSpringX(DependencyObject d, double v) => d.SetValue(SpringXProperty, v);
    public static double GetSpringScale(DependencyObject d) => (double)d.GetValue(SpringScaleProperty);
    public static void SetSpringScale(DependencyObject d, double v) => d.SetValue(SpringScaleProperty, v);

    private static readonly DependencyProperty SpringXStateProperty =
        DependencyProperty.RegisterAttached("SpringXState", typeof(Spring), typeof(Fx));
    private static readonly DependencyProperty SpringScaleStateProperty =
        DependencyProperty.RegisterAttached("SpringScaleState", typeof(Spring), typeof(Fx));

    [ThreadStatic] private static bool _immediate;

    /// <summary>Moves an element to X without animating (first placement, resize).</summary>
    public static void JumpX(UIElement el, double x)
    {
        _immediate = true;
        try
        {
            SetSpringX(el, x);
            (el.GetValue(SpringXStateProperty) as Spring)?.JumpTo(x);
        }
        finally { _immediate = false; }
    }

    private static void OnSpringX(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el) return;
        var spring = el.GetValue(SpringXStateProperty) as Spring;
        if (spring == null)
        {
            var (_, translate) = TransformHelper.Ensure(el);
            spring = new Spring(v => translate.X = v, (double)e.OldValue) { Precision = 0.02 };
            el.SetValue(SpringXStateProperty, spring);
        }
        Drive(el, spring, (double)e.NewValue);
    }

    private static void OnSpringScale(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el) return;
        var spring = el.GetValue(SpringScaleStateProperty) as Spring;
        if (spring == null)
        {
            var (scale, _) = TransformHelper.Ensure(el);
            spring = new Spring(v => { scale.ScaleX = v; scale.ScaleY = v; }, (double)e.OldValue)
            {
                Precision = 0.0005,
                Stiffness = 700,
                Damping = 30
            };
            el.SetValue(SpringScaleStateProperty, spring);
        }
        Drive(el, spring, (double)e.NewValue);
    }

    private static void Drive(UIElement el, Spring spring, double target)
    {
        if (!_immediate && el is FrameworkElement { IsLoaded: true, IsVisible: true })
            spring.AnimateTo(target);
        else
            spring.JumpTo(target);
    }

    // ─────────────────────────────── Reveal ───────────────────────────────

    /// <summary>Fade + slide in/out. Null = unmanaged. Layout space is kept unless RevealCollapse.</summary>
    public static readonly DependencyProperty RevealProperty = DependencyProperty.RegisterAttached(
        "Reveal", typeof(bool?), typeof(Fx), new PropertyMetadata(null, OnReveal));

    public static readonly DependencyProperty RevealCollapseProperty = DependencyProperty.RegisterAttached(
        "RevealCollapse", typeof(bool), typeof(Fx), new PropertyMetadata(false));

    public static readonly DependencyProperty RevealOffsetProperty = DependencyProperty.RegisterAttached(
        "RevealOffset", typeof(double), typeof(Fx), new PropertyMetadata(4.0));

    public static bool? GetReveal(DependencyObject d) => (bool?)d.GetValue(RevealProperty);
    public static void SetReveal(DependencyObject d, bool? v) => d.SetValue(RevealProperty, v);
    public static bool GetRevealCollapse(DependencyObject d) => (bool)d.GetValue(RevealCollapseProperty);
    public static void SetRevealCollapse(DependencyObject d, bool v) => d.SetValue(RevealCollapseProperty, v);
    public static double GetRevealOffset(DependencyObject d) => (double)d.GetValue(RevealOffsetProperty);
    public static void SetRevealOffset(DependencyObject d, double v) => d.SetValue(RevealOffsetProperty, v);

    private static void OnReveal(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el || e.NewValue is not bool show) return;
        bool collapse = GetRevealCollapse(el);
        double offset = GetRevealOffset(el);
        var (_, translate) = TransformHelper.Ensure(el);

        el.IsHitTestVisible = show;
        bool animate = el.IsLoaded && (show ? IsAncestorVisible(el) : el.IsVisible);
        if (!animate)
        {
            el.BeginAnimation(UIElement.OpacityProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            el.Opacity = show ? 1 : 0;
            translate.Y = show ? 0 : offset;
            if (collapse) el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (show)
        {
            if (collapse && el.Visibility != Visibility.Visible)
            {
                el.BeginAnimation(UIElement.OpacityProperty, null);
                el.Opacity = 0;
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = offset;
                el.Visibility = Visibility.Visible;
            }
            el.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(1, Motion.Base) { EasingFunction = Motion.Standard });
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, Motion.Slow) { EasingFunction = Motion.Standard });
        }
        else
        {
            // Hidden again before it ever showed (e.g. shown and hidden within one frame):
            // collapse now, or the invisible element holds its space for the whole fade.
            if (collapse && el.Opacity < 0.02)
            {
                el.BeginAnimation(UIElement.OpacityProperty, null);
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                el.Opacity = 0;
                translate.Y = offset;
                el.Visibility = Visibility.Collapsed;
                return;
            }

            var fade = new DoubleAnimation(0, Motion.Fast) { EasingFunction = Motion.Exit };
            if (collapse)
                fade.Completed += (_, _) =>
                {
                    if (GetReveal(el) == false) el.Visibility = Visibility.Collapsed;
                };
            el.BeginAnimation(UIElement.OpacityProperty, fade);
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(offset, Motion.Fast) { EasingFunction = Motion.Exit });
        }
    }

    private static bool IsAncestorVisible(FrameworkElement el) =>
        VisualTreeHelper.GetParent(el) is not UIElement p || p.IsVisible;

    // ─────────────────────────────── Enter on load ───────────────────────────────

    /// <summary>Plays a short fade/slide-in the first time the element loads (list item insertion).</summary>
    public static readonly DependencyProperty EnterOnLoadProperty = DependencyProperty.RegisterAttached(
        "EnterOnLoad", typeof(bool), typeof(Fx), new PropertyMetadata(false, OnEnterOnLoad));

    public static bool GetEnterOnLoad(DependencyObject d) => (bool)d.GetValue(EnterOnLoadProperty);
    public static void SetEnterOnLoad(DependencyObject d, bool v) => d.SetValue(EnterOnLoadProperty, v);

    private static void OnEnterOnLoad(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el || e.NewValue is not true) return;
        el.Opacity = 0;
        el.Loaded += Play;

        void Play(object s, RoutedEventArgs a)
        {
            el.Loaded -= Play;
            var (_, translate) = TransformHelper.Ensure(el);
            translate.Y = 6;
            el.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, Motion.Slow) { EasingFunction = Motion.Standard });
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(6, 0, Motion.Slow) { EasingFunction = Motion.Standard });
        }
    }
}

/// <summary>
/// Palette inputs for shared control templates. A style sets the colours for each state; the
/// template feeds them to <see cref="Fx"/> so every variant shares one interaction model.
/// </summary>
public static class Skin
{
    public static readonly DependencyProperty FillProperty = Reg("Fill");
    public static readonly DependencyProperty FillHoverProperty = Reg("FillHover");
    public static readonly DependencyProperty FillPressedProperty = Reg("FillPressed");
    public static readonly DependencyProperty StrokeProperty = Reg("Stroke");
    public static readonly DependencyProperty StrokeHoverProperty = Reg("StrokeHover");
    public static readonly DependencyProperty TextProperty = Reg("Text");
    public static readonly DependencyProperty TextHoverProperty = Reg("TextHover");

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius", typeof(CornerRadius), typeof(Skin), new FrameworkPropertyMetadata(new CornerRadius(6)));

    public static readonly DependencyProperty HasErrorProperty = DependencyProperty.RegisterAttached(
        "HasError", typeof(bool), typeof(Skin), new FrameworkPropertyMetadata(false));

    private static DependencyProperty Reg(string name) => DependencyProperty.RegisterAttached(
        name, typeof(Color), typeof(Skin), new FrameworkPropertyMetadata(Colors.Transparent));

    public static Color GetFill(DependencyObject d) => (Color)d.GetValue(FillProperty);
    public static void SetFill(DependencyObject d, Color v) => d.SetValue(FillProperty, v);
    public static Color GetFillHover(DependencyObject d) => (Color)d.GetValue(FillHoverProperty);
    public static void SetFillHover(DependencyObject d, Color v) => d.SetValue(FillHoverProperty, v);
    public static Color GetFillPressed(DependencyObject d) => (Color)d.GetValue(FillPressedProperty);
    public static void SetFillPressed(DependencyObject d, Color v) => d.SetValue(FillPressedProperty, v);
    public static Color GetStroke(DependencyObject d) => (Color)d.GetValue(StrokeProperty);
    public static void SetStroke(DependencyObject d, Color v) => d.SetValue(StrokeProperty, v);
    public static Color GetStrokeHover(DependencyObject d) => (Color)d.GetValue(StrokeHoverProperty);
    public static void SetStrokeHover(DependencyObject d, Color v) => d.SetValue(StrokeHoverProperty, v);
    public static Color GetText(DependencyObject d) => (Color)d.GetValue(TextProperty);
    public static void SetText(DependencyObject d, Color v) => d.SetValue(TextProperty, v);
    public static Color GetTextHover(DependencyObject d) => (Color)d.GetValue(TextHoverProperty);
    public static void SetTextHover(DependencyObject d, Color v) => d.SetValue(TextHoverProperty, v);
    public static CornerRadius GetCornerRadius(DependencyObject d) => (CornerRadius)d.GetValue(CornerRadiusProperty);
    public static void SetCornerRadius(DependencyObject d, CornerRadius v) => d.SetValue(CornerRadiusProperty, v);
    public static bool GetHasError(DependencyObject d) => (bool)d.GetValue(HasErrorProperty);
    public static void SetHasError(DependencyObject d, bool v) => d.SetValue(HasErrorProperty, v);
}
