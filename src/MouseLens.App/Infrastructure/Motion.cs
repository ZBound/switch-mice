using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MouseLens.App.Infrastructure;

/// <summary>CSS-style cubic-bezier(x1, y1, x2, y2) easing.</summary>
public sealed class CubicBezierEase : IEasingFunction
{
    private readonly double _cx, _bx, _ax, _cy, _by, _ay;

    public CubicBezierEase(double x1, double y1, double x2, double y2)
    {
        _cx = 3 * x1; _bx = 3 * (x2 - x1) - _cx; _ax = 1 - _cx - _bx;
        _cy = 3 * y1; _by = 3 * (y2 - y1) - _cy; _ay = 1 - _cy - _by;
    }

    public double Ease(double t)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        double u = SolveCurveX(t);
        return ((_ay * u + _by) * u + _cy) * u;
    }

    private double SampleX(double u) => ((_ax * u + _bx) * u + _cx) * u;
    private double SampleDx(double u) => (3 * _ax * u + 2 * _bx) * u + _cx;

    private double SolveCurveX(double x)
    {
        double u = x;
        for (int i = 0; i < 8; i++)
        {
            double err = SampleX(u) - x;
            if (Math.Abs(err) < 1e-6) return u;
            double d = SampleDx(u);
            if (Math.Abs(d) < 1e-6) break;
            u -= err / d;
        }

        double lo = 0, hi = 1;
        u = x;
        while (lo < hi)
        {
            double v = SampleX(u);
            if (Math.Abs(v - x) < 1e-6) return u;
            if (x > v) lo = u; else hi = u;
            u = (hi - lo) * 0.5 + lo;
            if (hi - lo < 1e-7) break;
        }
        return u;
    }
}

public static class Motion
{
    /// <summary>Standard productive curve: quick start, long gentle settle.</summary>
    public static readonly IEasingFunction Standard = new CubicBezierEase(0.2, 0, 0, 1);
    /// <summary>Exit curve: accelerate away.</summary>
    public static readonly IEasingFunction Exit = new CubicBezierEase(0.4, 0, 1, 1);

    public static readonly Duration Fast = new(TimeSpan.FromMilliseconds(120));
    public static readonly Duration Base = new(TimeSpan.FromMilliseconds(180));
    public static readonly Duration Slow = new(TimeSpan.FromMilliseconds(240));
}

/// <summary>
/// Interruptible damped spring. Retargeting mid-flight keeps the current velocity, so motion
/// never "restarts" — it bends toward the new target like a physical object.
/// </summary>
public sealed class Spring
{
    private readonly Action<double> _apply;

    public Spring(Action<double> apply, double initial = 0)
    {
        _apply = apply;
        Value = Target = initial;
    }

    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; private set; }
    public double Stiffness { get; set; } = 520;
    public double Damping { get; set; } = 36;
    public double Precision { get; set; } = 0.01;

    public void AnimateTo(double target)
    {
        Target = target;
        if (Math.Abs(Value - target) < Precision && Math.Abs(Velocity) < Precision)
        {
            JumpTo(target);
            return;
        }
        SpringTicker.Add(this);
    }

    public void JumpTo(double value)
    {
        SpringTicker.Remove(this);
        Value = Target = value;
        Velocity = 0;
        _apply(value);
    }

    /// <returns>true while the spring is still moving.</returns>
    internal bool Step(double dt)
    {
        const double h = 1.0 / 240.0;
        double remaining = Math.Min(dt, 1.0 / 20.0);
        while (remaining > 1e-9)
        {
            double step = Math.Min(h, remaining);
            double accel = -Stiffness * (Value - Target) - Damping * Velocity;
            Velocity += accel * step;
            Value += Velocity * step;
            remaining -= step;
        }

        bool settled = Math.Abs(Value - Target) < Precision && Math.Abs(Velocity) < Precision * 10;
        if (settled)
        {
            Value = Target;
            Velocity = 0;
        }
        _apply(Value);
        return !settled;
    }
}

/// <summary>One CompositionTarget.Rendering subscription shared by all active springs.</summary>
internal static class SpringTicker
{
    private static readonly List<Spring> Active = new();
    private static readonly List<Spring> Scratch = new();
    private static TimeSpan _last = TimeSpan.Zero;
    private static bool _hooked;

    public static void Add(Spring s)
    {
        if (!Active.Contains(s)) Active.Add(s);
        if (_hooked) return;
        _hooked = true;
        _last = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    public static void Remove(Spring s) => Active.Remove(s);

    private static void OnRendering(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (_last == TimeSpan.Zero) { _last = now; return; }
        double dt = (now - _last).TotalSeconds;
        if (dt <= 0) return;
        _last = now;

        Scratch.Clear();
        Scratch.AddRange(Active);
        foreach (var s in Scratch)
            if (!s.Step(dt)) Active.Remove(s);

        if (Active.Count == 0)
        {
            CompositionTarget.Rendering -= OnRendering;
            _hooked = false;
        }
    }
}

internal static class TransformHelper
{
    private static readonly DependencyProperty OwnedProperty =
        DependencyProperty.RegisterAttached("Owned", typeof(TransformGroup), typeof(TransformHelper));

    /// <summary>Gets (or installs) a Scale+Translate group on the element's RenderTransform.</summary>
    public static (ScaleTransform Scale, TranslateTransform Translate) Ensure(UIElement el)
    {
        if (el.GetValue(OwnedProperty) is TransformGroup g && ReferenceEquals(el.RenderTransform, g))
            return ((ScaleTransform)g.Children[0], (TranslateTransform)g.Children[1]);

        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform();
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);
        el.RenderTransform = group;
        el.SetValue(OwnedProperty, group);
        return (scale, translate);
    }
}
