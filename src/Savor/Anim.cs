using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Savor;

/// <summary>
/// Small one-shot motions (from Anthony's animation hub, rebuilt for WPF). Each runs once, under half a second, on one
/// small element, then stops: nothing loops and nothing runs in the background.
/// </summary>
public static class Anim
{
    static readonly IEasingFunction Out = new CubicEase { EasingMode = EasingMode.EaseOut };
    static readonly IEasingFunction Spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };

    /// <summary>
    /// from → to over ms. With a delay the element holds the "from" value while it waits (a plain BeginTime would show
    /// the finished state first, then jump back to the start: a flicker on staggered lists).
    /// </summary>
    static AnimationTimeline D(double from, double to, int ms, int delay = 0, IEasingFunction? ease = null)
    {
        if (delay <= 0) return new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease ?? Out };
        var k = new DoubleAnimationUsingKeyFrames();
        k.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        k.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));
        k.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + ms)), ease ?? Out));
        return k;
    }

    static (ScaleTransform s, TranslateTransform t) Transforms(UIElement el)
    {
        if (el.RenderTransform is TransformGroup g && g.Children.Count == 2 && g.Children[0] is ScaleTransform s0 && g.Children[1] is TranslateTransform t0)
            return (s0, t0);
        var s = new ScaleTransform();
        var t = new TranslateTransform();
        el.RenderTransform = new TransformGroup { Children = { s, t } };
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        return (s, t);
    }

    /// <summary>Grows in from slightly smaller with a little overshoot, fading in (a new clip card, a badge).</summary>
    public static void PopIn(UIElement el, double from = 0.86, int ms = 360, int delay = 0)
    {
        var (s, _) = Transforms(el);
        s.BeginAnimation(ScaleTransform.ScaleXProperty, D(from, 1, ms, delay, Spring));
        s.BeginAnimation(ScaleTransform.ScaleYProperty, D(from, 1, ms, delay, Spring));
        el.BeginAnimation(UIElement.OpacityProperty, D(0, 1, ms * 2 / 3, delay));
    }

    /// <summary>Rises a few pixels while fading in (a notification arriving).</summary>
    public static void RiseIn(UIElement el, double dy = 10, int ms = 220, int delay = 0)
    {
        var (_, t) = Transforms(el);
        t.BeginAnimation(TranslateTransform.YProperty, D(dy, 0, ms, delay));
        el.BeginAnimation(UIElement.OpacityProperty, D(0, 1, ms, delay));
    }

    /// <summary>Slides in sideways while fading in (filter chips, a side panel).</summary>
    public static void SlideIn(UIElement el, double dx = -10, int ms = 300, int delay = 0)
    {
        var (_, t) = Transforms(el);
        t.BeginAnimation(TranslateTransform.XProperty, D(dx, 0, ms, delay));
        el.BeginAnimation(UIElement.OpacityProperty, D(0, 1, ms, delay));
    }

    /// <summary>Grows out from its left edge (a bar filling to its value).</summary>
    public static void GrowX(UIElement el, int ms = 650, int delay = 0)
    {
        var (s, _) = Transforms(el);
        el.RenderTransformOrigin = new Point(0, 0.5);
        s.BeginAnimation(ScaleTransform.ScaleXProperty, D(0, 1, ms, delay, new CubicEase { EasingMode = EasingMode.EaseInOut }));
    }

    /// <summary>A quick swell and settle (a count that just went up).</summary>
    public static void Bump(UIElement el, double to = 1.4, int ms = 340)
    {
        var (s, _) = Transforms(el);
        var k = new DoubleAnimationUsingKeyFrames();
        k.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms * 0.4)), Out));
        k.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)), Spring));
        s.BeginAnimation(ScaleTransform.ScaleXProperty, k);
        s.BeginAnimation(ScaleTransform.ScaleYProperty, k.Clone());
    }

    /// <summary>Lands from bigger, like a rubber stamp (the save badge).</summary>
    public static void Stamp(UIElement el, int ms = 380, int delay = 0)
    {
        var (s, _) = Transforms(el);
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.6 };
        s.BeginAnimation(ScaleTransform.ScaleXProperty, D(1.7, 1, ms, delay, ease));
        s.BeginAnimation(ScaleTransform.ScaleYProperty, D(1.7, 1, ms, delay, ease));
        el.BeginAnimation(UIElement.OpacityProperty, D(0, 1, ms / 2, delay));
    }

    /// <summary>Pushed down and released, like a key being pressed.</summary>
    public static void Press(UIElement el, int delay = 0, double depth = 2.5, int ms = 240)
    {
        var (_, t) = Transforms(el);
        var k = new DoubleAnimationUsingKeyFrames();
        k.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));
        k.KeyFrames.Add(new EasingDoubleKeyFrame(depth, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + ms * 0.45)), Out));
        k.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + ms)), Out));
        t.BeginAnimation(TranslateTransform.YProperty, k);
    }

    /// <summary>A short side-to-side shake (a warning that wants attention).</summary>
    public static void Shake(UIElement el, int delay = 0, double dist = 3, int ms = 400)
    {
        var (_, t) = Transforms(el);
        var k = new DoubleAnimationUsingKeyFrames();
        k.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));
        double[] at = { 0.2, 0.4, 0.6, 0.8, 1 };
        double[] v = { -dist, dist, -dist * 0.6, dist * 0.6, 0 };
        for (int i = 0; i < at.Length; i++)
            k.KeyFrames.Add(new LinearDoubleKeyFrame(v[i], KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + ms * at[i]))));
        t.BeginAnimation(TranslateTransform.XProperty, k);
    }

    /// <summary>One full turn, then fades out (the restart arrows before the tick replaces them).</summary>
    public static void SpinAway(UIElement el, int ms = 700)
    {
        var r = new RotateTransform();
        el.RenderTransform = r;
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        r.BeginAnimation(RotateTransform.AngleProperty, D(0, 360, ms, 0, new CubicEase { EasingMode = EasingMode.EaseInOut }));
        el.BeginAnimation(UIElement.OpacityProperty, D(1, 0, 160, ms));
    }

    /// <summary>
    /// Counts a number up to its value, eased (sizes and counts as they appear). Runs on a timer only for ms, then stops;
    /// the final text is exactly format(to).
    /// </summary>
    public static void CountUp(TextBlock tb, double to, Func<double, string> format, int ms = 600, int delay = 0)
    {
        tb.Text = format(0);
        var start = DateTime.UtcNow.AddMilliseconds(delay);
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            double k = (DateTime.UtcNow - start).TotalMilliseconds / ms;
            if (k < 0) return;
            if (k >= 1) { timer.Stop(); tb.Text = format(to); return; }
            tb.Text = format(to * (1 - Math.Pow(1 - k, 3)));
        };
        timer.Start();
    }

    /// <summary>An arc of a ring, clockwise from the top, for a progress ring of the given size.</summary>
    public static Geometry Arc(double size, double thickness, double frac)
    {
        frac = Math.Clamp(frac, 0, 0.9999);
        double r = (size - thickness) / 2, c = size / 2;
        double a = frac * 2 * Math.PI;
        var start = new Point(c, c - r);
        var end = new Point(c + r * Math.Sin(a), c - r * Math.Cos(a));
        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, frac > 0.5, SweepDirection.Clockwise, true));
        var g = new PathGeometry { Figures = { fig } };
        g.Freeze();
        return g;
    }

    /// <summary>Drops in from above with a small bounce (a marker pin).</summary>
    public static void DropIn(UIElement el, double dy = -14, int ms = 420, int delay = 0)
    {
        var (_, t) = Transforms(el);
        t.BeginAnimation(TranslateTransform.YProperty, D(dy, 0, ms, delay, new BounceEase { EasingMode = EasingMode.EaseOut, Bounces = 2, Bounciness = 3 }));
        el.BeginAnimation(UIElement.OpacityProperty, D(0, 1, ms / 3, delay));
    }

    /// <summary>Shrinks and fades away, then calls done (captures being removed).</summary>
    public static void ShrinkOut(UIElement el, int ms = 220, Action? done = null)
    {
        var (s, _) = Transforms(el);
        var a = D(1, 0.8, ms);
        if (done != null) a.Completed += (_, _) => done();
        s.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        s.BeginAnimation(ScaleTransform.ScaleYProperty, D(1, 0.8, ms));
        el.BeginAnimation(UIElement.OpacityProperty, D(1, 0, ms));
    }

    /// <summary>Draws a stroked path from start to end (a checkmark being ticked).</summary>
    public static void Draw(Shape path, double length, int ms = 340, int delay = 0)
    {
        double units = length / Math.Max(0.1, path.StrokeThickness); // dash lengths are in stroke widths
        path.StrokeDashArray = new DoubleCollection { units, units };
        path.BeginAnimation(Shape.StrokeDashOffsetProperty, D(units, 0, ms, delay));
    }

    /// <summary>An iris closing and opening, like a camera shutter.</summary>
    public static void Shutter(UIElement iris, int ms = 380, int delay = 0)
    {
        var (s, _) = Transforms(iris);
        var k = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.FromMilliseconds(delay) };
        k.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0)));
        k.KeyFrames.Add(new EasingDoubleKeyFrame(0.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms * 0.4)), Out));
        k.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)), Out));
        s.BeginAnimation(ScaleTransform.ScaleXProperty, k);
        s.BeginAnimation(ScaleTransform.ScaleYProperty, k.Clone());
    }
}
