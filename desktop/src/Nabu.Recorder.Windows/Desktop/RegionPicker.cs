using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Nabu.Recorder.Core.Geometry;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Nabu.Recorder.Windows.Desktop;

/// <summary>
/// DSK-03, DSK-04, CAP-13 (ADR 0082): the region picker. When a recording starts in region mode, a dimmed window covers
/// each monitor and the person drags a rectangle on one of them. Releasing the mouse takes it; Enter takes the region
/// shown (the one chosen last time, or the one being dragged); Esc cancels, and the recording does not start. Each window
/// covers exactly its monitor and has that monitor's DPI (the recorder is Per-Monitor V2 aware), and the mouse is turned
/// back into the physical pixels it came from, so the region is exact at every scale. Like every window of the recorder
/// the picker is excluded from capture, and it is closed, with the front given back to the window that had it, before
/// the recording takes its first screenshot.
/// </summary>
public static class RegionPicker
{
    /// <summary>How long to wait after the picker closes, so the screen is drawn again without it before the first capture.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(150);

    /// <summary>What the picker says, at the top of each monitor.</summary>
    public const string Instructions = "Drag to choose the part of the screen to record. Enter keeps the region shown; Esc cancels.";

    /// <summary>
    /// Shows the picker and returns the region chosen, in physical pixels with its monitor's scale; null when the person
    /// pressed Esc or <paramref name="cancellationToken"/> was cancelled. Call it on a WPF (single-threaded apartment)
    /// thread whose dispatcher runs. <paramref name="last"/>, the region chosen last time, is shown first when a monitor
    /// still holds it, so Enter keeps it.
    /// </summary>
    public static async Task<CaptureArea?> PickAsync(PixelRect? last, CancellationToken cancellationToken)
    {
        var monitors = NativeWindows.Monitors();
        if (monitors.Count == 0)
        {
            return null;
        }

        var dispatcher = Dispatcher.CurrentDispatcher;
        var previous = PInvoke.GetForegroundWindow();
        var picking = new Picking(monitors, last is { } rect ? CaptureGeometry.ChosenRegion(monitors, rect) : null);
        CaptureArea? region;
        using (cancellationToken.Register(() => dispatcher.InvokeAsync(() => picking.Finish(null))))
        {
            picking.Show();
            region = await picking.Result;
        }

        if (!previous.IsNull && PInvoke.IsWindow(previous))
        {
            PInvoke.SetForegroundWindow(previous);
        }

        await Task.Delay(SettleTime, CancellationToken.None);
        return cancellationToken.IsCancellationRequested ? null : region;
    }

    /// <summary>One run of the picker: its windows, the drag, and the answer.</summary>
    private sealed class Picking(IReadOnlyList<MonitorInfo> monitors, CaptureArea? shown)
    {
        private readonly List<Overlay> _overlays = [];
        private readonly TaskCompletionSource<CaptureArea?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private PixelPoint? _start;
        private PixelRect _dragged;

        public Task<CaptureArea?> Result => _result.Task;

        public bool Dragging => _start is not null;

        public void Show()
        {
            foreach (var monitor in monitors)
            {
                var overlay = new Overlay(monitor, this);
                _overlays.Add(overlay);
                overlay.Show();
            }

            Redraw();

            // Keyboard input (Enter, Esc) goes to the window on the monitor the mouse is on.
            var cursor = PInvoke.GetCursorPos(out var point) ? new PixelPoint(point.X, point.Y) : default;
            var under = CaptureGeometry.MonitorAt(monitors, cursor);
            if (_overlays.Find(o => o.Monitor == under) is { } active)
            {
                active.Activate();
                Keyboard.Focus(active);
            }
        }

        public void Begin(PixelPoint point)
        {
            _start = point;
            _dragged = CaptureGeometry.DragRectangle(monitors, point, point);
            Redraw();
        }

        public void Move(PixelPoint point)
        {
            if (_start is { } start)
            {
                _dragged = CaptureGeometry.DragRectangle(monitors, start, point);
                Redraw();
            }
        }

        /// <summary>Releasing the mouse takes the rectangle; one too small to be a region (a click) is ignored.</summary>
        public void End(PixelPoint point)
        {
            if (_start is not { } start)
            {
                return;
            }

            _start = null;
            if (CaptureGeometry.ChosenRegion(monitors, CaptureGeometry.DragRectangle(monitors, start, point)) is { } region)
            {
                Finish(region);
                return;
            }

            Redraw();
        }

        /// <summary>The drag stopped without the mouse being released (another window took the mouse).</summary>
        public void Abandon()
        {
            _start = null;
            Redraw();
        }

        /// <summary>Enter: the rectangle being dragged, when it is big enough, or else the region shown.</summary>
        public void Accept()
        {
            var region = Dragging ? CaptureGeometry.ChosenRegion(monitors, _dragged) : shown;
            if (region is not null)
            {
                Finish(region);
            }
        }

        public void Finish(CaptureArea? region)
        {
            if (_result.Task.IsCompleted)
            {
                return;
            }

            _start = null;
            foreach (var overlay in _overlays)
            {
                overlay.Close();
            }

            _result.TrySetResult(region);
        }

        private void Redraw()
        {
            var rect = Dragging ? _dragged : shown?.Bounds;
            foreach (var overlay in _overlays)
            {
                overlay.Draw(rect);
            }
        }
    }

    /// <summary>The dimmed window over one monitor, with the rectangle where it falls on that monitor.</summary>
    private sealed class Overlay : Window
    {
        private static readonly Brush Dim = Frozen(Color.FromArgb(0x80, 0x10, 0x10, 0x10));
        private static readonly Brush Chosen = Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        private static readonly Brush HintBackground = Frozen(Color.FromArgb(0xE6, 0x20, 0x20, 0x20));

        private readonly Picking _picking;
        private readonly Canvas _canvas = new();
        private readonly Rectangle _rectangle = new()
        {
            Stroke = Brushes.White,
            StrokeThickness = 2,
            Fill = Chosen,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };

        private PixelRect? _drawn;

        public Overlay(MonitorInfo monitor, Picking picking)
        {
            Monitor = monitor;
            _picking = picking;
            Title = "Nabu: choose the part of the screen to record";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Dim;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Cursor = Cursors.Cross;
            Focusable = true;

            _canvas.Children.Add(_rectangle);
            var hint = new Border
            {
                Background = HintBackground,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 24, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = new TextBlock { Text = Instructions, Foreground = Brushes.White, FontSize = 14, TextWrapping = TextWrapping.Wrap },
            };
            Content = new Grid { Children = { _canvas, hint } };

            // CAP-13: never in a screenshot; then cover the monitor exactly, in physical pixels.
            SourceInitialized += (_, _) =>
            {
                DisplaySettings.ExcludeFromCapture(Handle);
                Place();
            };

            // Moving onto a monitor with another DPI makes WPF resize the window for it; put it back over the monitor.
            DpiChanged += (_, _) => Dispatcher.InvokeAsync(Place);
            Loaded += (_, _) => Place();

            MouseLeftButtonDown += (_, e) =>
            {
                CaptureMouse();
                _picking.Begin(Physical(e));
                e.Handled = true;
            };
            MouseMove += (_, e) =>
            {
                if (IsMouseCaptured)
                {
                    _picking.Move(Physical(e));
                }
            };
            MouseLeftButtonUp += (_, e) =>
            {
                if (IsMouseCaptured)
                {
                    var point = Physical(e);
                    _picking.End(point);
                    ReleaseMouseCapture();
                    e.Handled = true;
                }
            };
            LostMouseCapture += (_, _) =>
            {
                if (_picking.Dragging)
                {
                    _picking.Abandon();
                }
            };
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    _picking.Finish(null);
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter)
                {
                    _picking.Accept();
                    e.Handled = true;
                }
            };
        }

        public MonitorInfo Monitor { get; }

        private nint Handle => new WindowInteropHelper(this).Handle;

        /// <summary>Shows the part of <paramref name="rect"/> (physical pixels on the virtual screen) on this monitor.</summary>
        public void Draw(PixelRect? rect)
        {
            _drawn = rect;
            var visible = rect is { } r ? r.Intersect(Monitor.Bounds) : default;
            if (visible.IsEmpty || Handle == 0)
            {
                _rectangle.Visibility = Visibility.Collapsed;
                return;
            }

            var logical = Dpi.RectToLogical(visible, VisualTreeHelper.GetDpi(this).DpiScaleX, Origin());
            Canvas.SetLeft(_rectangle, logical.X);
            Canvas.SetTop(_rectangle, logical.Y);
            _rectangle.Width = logical.Width;
            _rectangle.Height = logical.Height;
            _rectangle.Visibility = Visibility.Visible;
        }

        private static SolidColorBrush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private void Place()
        {
            var handle = Handle;
            if (handle == 0)
            {
                return;
            }

            var bounds = Monitor.Bounds;
            PInvoke.SetWindowPos((HWND)handle, default, bounds.X, bounds.Y, bounds.Width, bounds.Height, SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
            Draw(_drawn);
        }

        /// <summary>The window's top left in physical pixels: where it really is, which <see cref="Place"/> made the monitor's.</summary>
        private PixelPoint Origin() =>
            PInvoke.GetWindowRect((HWND)Handle, out var rect) ? new PixelPoint(rect.left, rect.top) : new PixelPoint(Monitor.Bounds.X, Monitor.Bounds.Y);

        /// <summary>The mouse in physical pixels on the virtual screen: WPF's logical position at this window's DPI, turned back.</summary>
        private PixelPoint Physical(MouseEventArgs e)
        {
            var position = e.GetPosition(this);
            return Dpi.PointToPhysical(position.X, position.Y, VisualTreeHelper.GetDpi(this).DpiScaleX, Origin());
        }
    }
}
