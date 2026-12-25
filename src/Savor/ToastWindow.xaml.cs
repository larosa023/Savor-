using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Savor;

/// <summary>Small non-activating notification shown bottom-right (doesn't steal focus from games).</summary>
public partial class ToastWindow : Window
{
    static ToastWindow? _current;
    readonly Action? _onClick;
    readonly DispatcherTimer _timer;

    readonly Action? _action;

    readonly string? _icon;
    readonly string? _keys;
    readonly double[]? _spikes;

    ToastWindow(string title, string body, bool error, Action? onClick, string? actionText = null, Action? action = null, string? icon = null,
                string? keys = null, double[]? spikes = null)
    {
        InitializeComponent();
        _icon = error && icon != "frames" ? null : icon;
        _keys = keys;
        _spikes = spikes;
        _action = action;
        if (action != null && actionText != null)
        {
            ActionText.Text = actionText;
            ActionButton.Visibility = Visibility.Visible;
        }
        // stay put while the mouse is on it, so the button can be clicked
        MouseEnter += (_, _) => { _timer?.Stop(); BeginAnimation(OpacityProperty, null); Opacity = 1; };
        MouseLeave += (_, _) => _timer?.Start();
        TitleText.Text = title;
        BodyText.Text = body;
        _onClick = onClick;
        if (error)
        {
            Badge.Background = (Brush)FindResource("RecSoftBrush");
            Glyph.Foreground = (Brush)FindResource("RecBrush");
            Glyph.Text = "";
        }
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(error ? 6 : action != null ? 5 : 3.5) };
        _timer.Tick += (_, _) => FadeOut();
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth;
            Top = area.Bottom - ActualHeight;
            BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
            Anim.RiseIn(Card);
            PlayIcon();
            _timer.Start();
        };
    }

    /// <param name="icon">"saved" (a tick draws itself), "shot" (camera shutter), "marker" (a flag drops in), "restart" (arrows
    /// turn into a tick), "frames" (a stutter graph, then the badge shakes), or null.</param>
    /// <param name="keys">With "saved": the shortcut that saved it ("Alt + F10"), shown pressing in before the badge stamps.</param>
    /// <param name="spikes">With "frames": where each stutter was in the last 30 s, 0 = oldest, 1 = now.</param>
    public static void Notify(string title, string body, bool error = false, Action? onClick = null,
                              string? actionText = null, Action? action = null, bool skipIsle = false, string? icon = null,
                              string? keys = null, double[]? spikes = null)
    {
        // With Isle running, Savor's notifications show on the island instead.
        if (!skipIsle && Core.IsleLink.Notify(title, body, error, onClick, actionText, action)) return;
        _current?.Close();
        _current = new ToastWindow(title, body, error, onClick, actionText, action, icon, keys, spikes);
        _current.Show();
    }

    System.Windows.Shapes.Polyline Tick(Brush b) => new()
    {
        Points = new PointCollection { new(10.5, 17.5), new(15, 22), new(23.5, 12.5) },
        Stroke = b, StrokeThickness = 2.6, StrokeLineJoin = PenLineJoin.Round,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
    };

    /// <summary>The badge's one-shot animation for this kind of notification.</summary>
    void PlayIcon()
    {
        if (_icon == null) return;
        var accent = (Brush)FindResource("AccentBrush");
        switch (_icon)
        {
            case "saved":
            {
                Glyph.Visibility = Visibility.Collapsed;
                IconCanvas.Visibility = Visibility.Visible;
                var tick = Tick(accent);
                IconCanvas.Children.Add(tick);
                if (_keys == null)
                {
                    // the badge pops, then a tick draws itself (hub: "Check draw")
                    Anim.PopIn(Badge, 0.6, 340);
                    Anim.Draw(tick, 19.4, 300, 140);
                    break;
                }
                // saved from the hotkey: the keys press in, then the badge lands like a stamp (hub: "Alt F10 stamp")
                KeysRow.Visibility = Visibility.Visible;
                int i = 0;
                foreach (var key in _keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (i > 0) KeysRow.Children.Add(new System.Windows.Controls.TextBlock
                        { Text = "+", FontSize = 10.5, Margin = new Thickness(4, 0, 4, 0), Foreground = (Brush)FindResource("FaintBrush"), VerticalAlignment = VerticalAlignment.Center });
                    var cap = new System.Windows.Controls.Border
                    {
                        CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 1), BorderThickness = new Thickness(1, 1, 1, 2),
                        Background = (Brush)FindResource("Surface3Brush"), BorderBrush = (Brush)FindResource("EdgeBrush"),
                        Child = new System.Windows.Controls.TextBlock { Text = key, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("TextBrush") },
                    };
                    KeysRow.Children.Add(cap);
                    Anim.Press(cap, 60 + i * 110);
                    i++;
                }
                Badge.Opacity = 0;
                Anim.Stamp(Badge, 380, 60 + i * 110);
                Anim.Draw(tick, 19.4, 280, 200 + i * 110);
                break;
            }
            case "restart":
            {
                // the arrows go round once and become a tick: capture is back (hub: "Reconnect")
                Glyph.Text = "\uE72C";
                IconCanvas.Visibility = Visibility.Visible;
                var tick = Tick((Brush)FindResource("LiveBrush"));
                tick.StrokeDashArray = new DoubleCollection { 100, 100 };
                tick.StrokeDashOffset = 100; // hidden until it draws
                IconCanvas.Children.Add(tick);
                Anim.SpinAway(Glyph, 700);
                Anim.Draw(tick, 19.4, 300, 760);
                break;
            }
            case "frames":
                PlayGraph();
                break;
            case "shot":
            {
                // camera icon with an iris that snaps shut and open (hub: "Camera shutter")
                Glyph.Text = "\uE722";
                var iris = new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = accent };
                System.Windows.Controls.Canvas.SetLeft(iris, 13.5); System.Windows.Controls.Canvas.SetTop(iris, 14);
                IconCanvas.Children.Add(iris);
                IconCanvas.Visibility = Visibility.Visible;
                Anim.PopIn(Badge, 0.7, 300);
                Anim.Shutter(iris, 380, 120);
                break;
            }
            case "marker":
                // a flag drops onto the timeline (hub: "Marker dropped")
                Glyph.Text = "\uE7C1";
                Anim.DropIn(Glyph, -14, 460, 60);
                break;
        }
    }

    /// <summary>A flat frame-time line with a spike at each stutter; the spikes light up as the line reaches them, then the badge shakes.</summary>
    void PlayGraph()
    {
        if (_spikes == null || _spikes.Length == 0) return;
        Graph.Visibility = Visibility.Visible;
        const double w = 240, baseY = 21;
        var rec = (Brush)FindResource("RecBrush");
        var pts = new PointCollection();
        var peaks = new System.Collections.Generic.List<Point>();
        var spikes = (double[])_spikes.Clone();
        Array.Sort(spikes);
        int si = 0;
        double lastX = 0;
        void Peak()
        {
            double sx = Math.Clamp(spikes[si] * w, Math.Min(lastX + 3, w - 3), w - 3);
            pts.Add(new Point(sx - 3, baseY));
            pts.Add(new Point(sx, 4));
            pts.Add(new Point(sx + 3, baseY));
            peaks.Add(new Point(sx, 4));
            lastX = sx + 3;
            si++;
        }
        for (double x = 0; x <= w; x += 6)
        {
            while (si < spikes.Length && spikes[si] * w <= x) Peak();
            if (x < lastX) continue;
            pts.Add(new Point(x, baseY + ((int)(x / 6) % 3 - 1) * 0.8)); // a little natural jitter
            lastX = x;
        }
        while (si < spikes.Length) Peak();
        var line = new System.Windows.Shapes.Polyline
        {
            Points = pts, Stroke = (Brush)FindResource("MutedBrush"), StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round,
        };
        Graph.Children.Add(line);
        const int drawMs = 700;
        double len = w + peaks.Count * 34; // close enough: each spike adds about 34 px of line
        Anim.Draw(line, len, drawMs, 80);
        foreach (var p in peaks)
        {
            var dot = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Fill = rec, Opacity = 0 };
            System.Windows.Controls.Canvas.SetLeft(dot, p.X - 3);
            System.Windows.Controls.Canvas.SetTop(dot, p.Y - 3);
            Graph.Children.Add(dot);
            Anim.PopIn(dot, 0, 260, 80 + (int)(drawMs * p.X / w));
        }
        Anim.Shake(Badge, 80 + drawMs + 60);
    }

    void Action_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // not also the toast's own click
        _action?.Invoke();
        FadeOut();
    }

    void FadeOut()
    {
        _timer.Stop();
        var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
        anim.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, anim);
    }

    void OnClick(object sender, MouseButtonEventArgs e)
    {
        _onClick?.Invoke();
        FadeOut();
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        if (_current == this) _current = null;
        base.OnClosed(e);
    }
}
