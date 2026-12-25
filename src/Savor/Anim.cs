using System;
using System.Windows;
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

    static DoubleAnimation D(double from, double to, int ms, int delay = 0, IEasingFunction? ease = null) =>
        new(from, to, TimeSpan.FromMilliseconds(ms)) { BeginTime = TimeSpan.FromMilliseconds(delay), EasingFunction = ease ?? Out };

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
    public static void RiseIn(UIElement el, double dy = 10, int ms = 220)
    {
        var (_, t) = Transforms(el);
        t.BeginAnimation(TranslateTransform.YProperty, D(dy, 0, ms));
        el.BeginAnimation(UIElement.OpacityProperty, D(0, 1, ms));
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
