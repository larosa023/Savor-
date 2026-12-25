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

    ToastWindow(string title, string body, bool error, Action? onClick, string? actionText = null, Action? action = null, string? icon = null)
    {
        InitializeComponent();
        _icon = error ? null : icon;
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

    /// <param name="icon">"saved" (a tick draws itself), "shot" (camera shutter), "marker" (a flag drops in), or null.</param>
    public static void Notify(string title, string body, bool error = false, Action? onClick = null,
                              string? actionText = null, Action? action = null, bool skipIsle = false, string? icon = null)
    {
        // With Isle running, Savor's notifications show on the island instead.
        if (!skipIsle && Core.IsleLink.Notify(title, body, error, onClick, actionText, action)) return;
        _current?.Close();
        _current = new ToastWindow(title, body, error, onClick, actionText, action, icon);
        _current.Show();
    }

    /// <summary>The badge's one-shot animation for this kind of notification.</summary>
    void PlayIcon()
    {
        if (_icon == null) return;
        var accent = (Brush)FindResource("AccentBrush");
        switch (_icon)
        {
            case "saved":
            {
                // the badge pops, then a tick draws itself (hub: "Alt F10 stamp" / "Check draw")
                Glyph.Visibility = Visibility.Collapsed;
                IconCanvas.Visibility = Visibility.Visible;
                var tick = new System.Windows.Shapes.Polyline
                {
                    Points = new PointCollection { new(10.5, 17.5), new(15, 22), new(23.5, 12.5) },
                    Stroke = accent, StrokeThickness = 2.6, StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                };
                IconCanvas.Children.Add(tick);
                Anim.PopIn(Badge, 0.6, 340);
                Anim.Draw(tick, 19.4, 300, 140);
                break;
            }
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
