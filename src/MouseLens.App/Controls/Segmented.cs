using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using MouseLens.App.Infrastructure;

namespace MouseLens.App.Controls;

/// <summary>
/// Segmented selector (tabs, DPI stages, polling rates). The selection pill is a single element
/// that springs between equal-width segments via RenderTransform — selection never rebuilds or
/// re-lays-out the items.
/// </summary>
public class Segmented : ListBox
{
    private FrameworkElement? _indicator;
    private bool _placed;
    private bool _pending;
    private bool _pendingAnimate;

    public Segmented()
    {
        SelectionMode = SelectionMode.Single;
        SizeChanged += (_, _) => Schedule(animate: false);
        Loaded += (_, _) => Schedule(animate: false);
        IsVisibleChanged += (_, _) => Schedule(animate: false);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _indicator = GetTemplateChild("PART_Indicator") as FrameworkElement;
        _placed = false;
        Schedule(animate: false);
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        // A segmented control always has a value: undo Ctrl+click deselection.
        if (SelectedIndex < 0 && e.RemovedItems.Count > 0 && Items.Contains(e.RemovedItems[0]))
        {
            SelectedItem = e.RemovedItems[0];
            return;
        }
        base.OnSelectionChanged(e);
        Schedule(animate: true);
    }

    protected override void OnItemsChanged(NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(e);
        Schedule(animate: false);
    }

    private void Schedule(bool animate)
    {
        _pendingAnimate |= animate;
        if (_pending) return;
        _pending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _pending = false;
            bool a = _pendingAnimate;
            _pendingAnimate = false;
            UpdateIndicator(a);
        }));
    }

    private void UpdateIndicator(bool animate)
    {
        if (_indicator?.Parent is not FrameworkElement host) return;

        if (SelectedIndex < 0 ||
            ItemContainerGenerator.ContainerFromIndex(SelectedIndex) is not FrameworkElement item ||
            !item.IsLoaded || item.ActualWidth <= 0 || !host.IsAncestorOf(item))
        {
            _indicator.Opacity = 0;
            _placed = false;
            return;
        }

        var p = item.TransformToAncestor(host).Transform(new Point(0, 0));
        _indicator.Width = item.ActualWidth;
        _indicator.Height = item.ActualHeight;
        _indicator.Margin = new Thickness(0, p.Y, 0, 0);

        if (animate && _placed && IsVisible)
            Fx.SetSpringX(_indicator, p.X);
        else
            Fx.JumpX(_indicator, p.X);

        _indicator.Opacity = 1;
        _placed = true;
    }
}
