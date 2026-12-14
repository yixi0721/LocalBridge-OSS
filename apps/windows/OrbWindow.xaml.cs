using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LocalBridge.Windows;

internal enum OrbEvent { Idle, Connected, Progress, Received, Failed, PreviewCode, Copied, Targets, Sent, VerificationCode, ReceivedText, TextCopied }

public partial class OrbWindow : Window
{
    private readonly MainWindow _main;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _timeout = new();
    private readonly nint _handle;
    private readonly DesktopGlass? _glass;
    private readonly Window? _backdrop;
    private readonly nint _backdropHandle;
    private OrbSettings _options = new();
    private OrbEvent _state;
    private Point _anchor, _press, _start;
    private Rect _work;
    private bool _dragging, _hover, _dim, _paused, _transparent;
    private bool _pressed, _cancelClick;
    private long _activity = Environment.TickCount64;
    private double _scale => VisualTreeHelper.GetDpi(this).DpiScaleX;
    private bool Animate => !_options.ReduceMotion && SystemParameters.ClientAreaAnimation;
    private double Diameter => Math.Clamp(_options.Diameter, 44, 72);
    private bool Compact => _state == OrbEvent.Idle || (_state == OrbEvent.Progress && !_hover);
    private readonly RadialGradientBrush _glow;

    internal OrbWindow(MainWindow main)
    {
        InitializeComponent();
        _main = main;
        Logo.Source = main.BrandMark;
        Resources["BridgeButton"] = main.FindResource("BridgeButton");
        CollapseButton.Content = BridgeIcon.Draw(Glyph.Close, "Muted", 21);
        CollapseButton.Click += (_, _) => CollapsePanel();
        Bubble.ContextMenu = new BridgeMenu(this, Bubble,
            ("悬浮球设置", "orb-menu-settings", () => _main.Reveal(true)),
            ("隐藏悬浮球", "orb-menu-hide", HideOrb));
        _glow = ((RadialGradientBrush)Light.Background).Clone();
        Light.Background = _glow;
        // The host backdrop brush requires Windows 11. On Windows 10 the WPF
        // surface supplies the whole effect, with a single input window.
        if (WindowsPlatform.IsWindows11)
        {
            // On a layered HWND the compositor covers WPF's own pixels. Keep
            // the backdrop below the interactive window.
            _backdrop = new Window
            {
                Width = Width, Height = Height, WindowStyle = WindowStyle.None,
                AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
                ShowInTaskbar = false, ShowActivated = false, ResizeMode = ResizeMode.NoResize,
                Title = "LocalBridge 毛玻璃",
            };
            _backdropHandle = new WindowInteropHelper(_backdrop).EnsureHandle();
            Owner = _backdrop;
        }
        _handle = new WindowInteropHelper(this).EnsureHandle();
        if (_backdrop is not null) _glass = DesktopGlass.TryCreate(_backdropHandle);
        Bubble.SizeChanged += (_, _) => LayoutBubble();
        Bubble.MouseEnter += (_, _) => Hover(true);
        Bubble.MouseLeave += (_, _) => Hover(false);
        Bubble.MouseLeftButtonDown += BeginMove;
        Bubble.MouseMove += Move;
        Bubble.MouseLeftButtonUp += Release;
        Bubble.LostMouseCapture += (_, _) => CancelGesture();
        Bubble.MouseRightButtonUp += (_, e) => { e.Handled = true; OpenMenu(); };
        Bubble.DragOver += DragFiles;
        Bubble.Drop += DropFiles;
        _timeout.Tick += (_, _) =>
        {
            // Expiry must not replace a preview between mouse-down and release.
            if (_state == OrbEvent.ReceivedText && _pressed) _timeout.Stop();
            else RestoreTransferState();
        };
        _poll.Tick += (_, _) => Poll();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(() => Place(_anchor, false));
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        Closed += (_, _) =>
        {
            Bubble.ContextMenu.IsOpen = false;
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            _timeout.Stop();
            _poll.Stop();
            _glass?.Dispose();
            _backdrop?.Close();
        };
    }

    private void DisplayChanged(object? sender, EventArgs args) =>
        Dispatcher.InvokeAsync(() => Place(_anchor, false));

    internal void Configure(OrbSettings options, AppearanceMode theme)
    {
        _options = options;
        BridgeTheme.Apply(this, theme, Animate);
        var primary = OrbDesktop.WorkArea(new Point());
        var initial = options.X is int x && options.Y is int y ? new Point(x, y)
            : new Point(primary.Right, primary.Top + primary.Height / 2);
        Place(initial, false);
        Wake();
        RefreshSystemEffects();
        Poll();
        _poll.Start();
    }

    internal void RefreshSystemEffects()
    {
        _transparent = !SystemParameters.HighContrast && Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "EnableTransparency", 1) is not 0;
        if (_glass is not null && IsVisible)
        {
            if (_transparent) _backdrop?.Show();
            else _backdrop?.Hide();
        }
        _glow.BeginAnimation(RadialGradientBrush.CenterProperty, Animate ? new PointAnimation(
            new Point(0.2, 0.1), new Point(0.78, 0.63), TimeSpan.FromSeconds(5))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever } : null);
        Refresh(false);
        LayoutBubble();
    }

    private void Poll()
    {
        SetSuppressed(_options.HideInFullScreen && OrbDesktop.FullScreen(_anchor, OrbDesktop.GetForegroundWindow()));
        if (!_paused && !_dim && _options.Fade && !_hover && _state == OrbEvent.Idle &&
            Environment.TickCount64 - _activity > 6000)
        {
            _dim = true;
            ApplyOpacity();
        }
    }

    private void SetSuppressed(bool hide)
    {
        if (hide && !_paused)
        {
            _paused = true;
            _hover = false;
            Bubble.ContextMenu.IsOpen = false;
            Hide();
            _backdrop?.Hide();
            Present(OrbEvent.Idle);
        }
        if (hide) return;
        if (!IsVisible)
        {
            _paused = false;
            if (_transparent && _glass is not null) _backdrop?.Show();
            Show();
            Place(_anchor, false);
            Wake();
            if (_fileProgress is not null) RestoreTransferState();
        }
    }

    private void Wake()
    {
        _activity = Environment.TickCount64;
        _dim = false;
        ApplyOpacity();
    }

    private void ApplyOpacity()
    {
        var target = Math.Clamp(_options.Opacity, 50, 100) / 100d * (_dim ? 0.48 : 1);
        Bubble.Opacity = target;
        LayoutBubble();
    }

    private void Hover(bool value)
    {
        if (_hover == value) return;
        _hover = value;
        Wake();
        if (_state is OrbEvent.Progress or OrbEvent.Idle) Refresh();
    }

    private void Place(Point point, bool snap)
    {
        _work = OrbDesktop.WorkArea(point);
        var gap = (Diameter / 2 + 12) * _scale;
        double Fit(double pos, double low, double high)
        {
            var margin = snap && _options.Snap ? 24 * _scale : 0;
            if (pos <= low + gap + margin) return low + gap;
            if (pos >= high - gap - margin) return high - gap;
            return pos;
        }
        _anchor = new Point(Fit(point.X, _work.Left, _work.Right), Fit(point.Y, _work.Top, _work.Bottom));
        if (_glass is not null) OrbDesktop.Center(_backdropHandle, _anchor, Width * _scale, Height * _scale);
        OrbDesktop.Center(_handle, _anchor, Width * _scale, Height * _scale);
        LayoutBubble();
    }

    private void BeginMove(object sender, MouseButtonEventArgs args)
    {
        if (Detail.IsMouseOver && _state is OrbEvent.Targets or OrbEvent.Received) return;
        BeginGesture(OrbDesktop.CursorPosition());
        if (!Bubble.CaptureMouse()) CancelGesture();
        args.Handled = true;
    }

    private void BeginGesture(Point cursor)
    {
        _press = cursor;
        _start = _anchor;
        _dragging = false;
        _pressed = true;
        _cancelClick = false;
    }

    private void CancelGesture()
    {
        _dragging = false;
        if (!_pressed) return;
        _pressed = false;
        _cancelClick = true;
        ResumeTextAfterGesture();
    }

    private void ResumeTextAfterGesture()
    {
        if (_state == OrbEvent.ReceivedText && (_deferredText != null || !_timeout.IsEnabled))
            RestoreTransferState();
    }

    private void Move(object sender, MouseEventArgs args)
    {
        if (!Bubble.IsMouseCaptured || args.LeftButton != MouseButtonState.Pressed) return;
        DragTo(OrbDesktop.CursorPosition());
    }

    private void DragTo(Point cursor)
    {
        var delta = cursor - _press;
        if (!_dragging && delta.Length < 5 * _scale) return;
        _dragging = true;
        Place(_start + delta, false);
    }

    private void Release(object sender, MouseButtonEventArgs args)
    {
        if (!Bubble.IsMouseCaptured) return;
        var moved = _dragging;
        _pressed = false;
        Bubble.ReleaseMouseCapture();
        EndGesture(moved);
        args.Handled = true;
    }

    private void EndGesture(bool moved)
    {
        _pressed = false;
        if (moved)
        {
            Place(_anchor, true);
            _main.SaveOrb(_options with { X = (int)Math.Round(_anchor.X), Y = (int)Math.Round(_anchor.Y) });
            ResumeTextAfterGesture();
        }
        else if (_cancelClick) ResumeTextAfterGesture();
        else if (_state == OrbEvent.Idle) _main.ToggleFromOrb();
        else if (_state == OrbEvent.ReceivedText) CopyReceivedText();
        else if (_state == OrbEvent.PreviewCode) CopyPreview();
        else if (_state == OrbEvent.VerificationCode) _main.CopyVerificationCode();
        else if (_state is not (OrbEvent.Copied or OrbEvent.TextCopied)) _main.Reveal();
    }

    private void LayoutBubble()
    {
        if (_work.IsEmpty || _work.Width == 0) return;
        var w = Bubble.ActualWidth;
        var h = Bubble.ActualHeight;
        if (w < 1 || h < 1) return;
        var s = _scale;
        // Shift only the expanded surface at a screen edge, never the saved anchor.
        double Offset(double center, double size, double start, double end)
        {
            var inset = Math.Min((end - start) / 2, (size / 2 + 6) * s);
            return Math.Clamp(center, start + inset, end - inset) - center;
        }
        var left = (Width - w) / 2 + Offset(_anchor.X, w, _work.Left, _work.Right) / s;
        var top = (Height - h) / 2 + Offset(_anchor.Y, h, _work.Top, _work.Bottom) / s;
        Canvas.SetLeft(Bubble, left);
        Canvas.SetTop(Bubble, top);
        var radius = Math.Min(Math.Min(w, h) / 2, h > 84 ? 24 : 42);
        Light.CornerRadius = Shade.CornerRadius = Tint.CornerRadius = new CornerRadius(radius);
        Interior.Clip = new RectangleGeometry(new Rect(0, 0, w, h), radius, radius);
        if (_transparent)
            _glass?.Update((float)(left*s), (float)(top*s), (float)(w*s), (float)(h*s),
                (float)(radius*s), (float)Bubble.Opacity);
    }

    private void Refresh(bool animate = true)
    {
        var compact = Compact;
        // Without desktop blur, keep the existing radial highlights and shadow,
        // but screen out more of the desktop behind text and action buttons.
        Tint.Opacity = (_transparent, _glass, compact) switch
        {
            (false, _, _) => 1,
            (true, not null, _) => 0.55,
            (true, null, true) => 0.76,
            _ => 0.92,
        };
        var size = Diameter * (_hover && Animate && _state == OrbEvent.Idle ? 1.08 : 1);
        Detail.Content = compact ? null : PanelContent();
        var (width, height) = compact ? (size, size) : PanelSize();
        CollapseButton.Visibility = compact || _state is OrbEvent.Copied or OrbEvent.TextCopied
            ? Visibility.Collapsed : Visibility.Visible;
        CollapseButton.VerticalAlignment = _state == OrbEvent.Targets ? VerticalAlignment.Top : VerticalAlignment.Center;
        CollapseButton.Margin = new Thickness(0, _state == OrbEvent.Targets ? 10 : 0, 10, 0);
        Logo.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        Logo.Width = Logo.Height = size * 0.55;
        Logo.Clip = new EllipseGeometry(new Rect(0, 0, Logo.Width, Logo.Height));
        Light.Opacity = _hover ? 1 : compact ? 0.78 : 0.4;
        Progress.Visibility = _state == OrbEvent.Progress && compact ? Visibility.Visible : Visibility.Collapsed;
        if (_state == OrbEvent.Progress)
        {
            var r = size / 2 - 3;
            var c = size / 2;
            var fraction = _fileProgress is { } file ? Math.Min(MainWindow.ProgressOf(file), 0.9999) : 0.64;
            var angle = fraction * 2 * Math.PI;
            var arc = new ArcSegment(new Point(c + Math.Sin(angle)*r, c - Math.Cos(angle)*r),
                new Size(r,r), 0, fraction > 0.5, SweepDirection.Clockwise, true);
            Progress.Data = new PathGeometry([new PathFigure(new Point(c, 3), [arc], false)]);
        }
        if (animate && Animate)
            Detail.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190)));
        else if (!Animate)
            Detail.BeginAnimation(OpacityProperty, null);
        Morph(WidthProperty, width);
        Morph(HeightProperty, height);

        void Morph(DependencyProperty property, double target)
        {
            var current = (double)Bubble.GetValue(property);
            Bubble.BeginAnimation(property, null);
            Bubble.SetValue(property, target);
            if (!animate || !Animate || Math.Abs(current - target) < 0.01) return;
            Bubble.BeginAnimation(property, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(245))
            {
                EasingFunction = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
        }
    }
}
