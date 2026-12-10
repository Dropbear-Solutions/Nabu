using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Imaging;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Queue;
using Nabu.Recorder.Core.Settings;

namespace Nabu.Recorder.Core.Recording;

public enum RecorderState
{
    Idle,
    Recording,
    Paused,
}

/// <summary>A step was kept on the computer; the preview shows it.</summary>
public sealed record StepRecorded(Guid RecordingId, QueuedStep Step, byte[]? Png);

/// <summary>
/// DSK-01, DSK-05 (ADR 0068): one recording. The hook callbacks only <see cref="Post"/> what happened and return at
/// once; a single worker takes signals off a bounded queue, in order, and does the slow part: the screenshot first (so it
/// shows the screen as it was when the button went down), then UI Automation, redaction and the step. A full queue drops
/// signals rather than ever holding up the person's mouse or keyboard. Typed text is read only with UI Automation, when
/// the control loses focus (DSK-02): a text control is followed from when it is clicked or gets the keyboard focus
/// (Tab, a shortcut, a dialog opening), and read when a click, Tab, Shift+Tab, Enter or the focus moving takes the
/// person elsewhere. A password control is never read: its step says only that a password was entered (PRV-01). The
/// keyboard hook reports shortcuts and those keys only, never text.
/// </summary>
public sealed partial class RecorderSession : IAsyncDisposable
{
    /// <summary>How many signals may wait for the worker.</summary>
    public const int QueueCapacity = 256;

    /// <summary>How long after a click on a check box its new state is read.</summary>
    public static readonly TimeSpan ToggleDelay = TimeSpan.FromMilliseconds(150);

    private readonly IDesktop _desktop;
    private readonly OfflineQueue _queue;
    private readonly RecorderSettings _settings;
    private readonly StepBuilder _builder;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Channel<InputSignal> _signals = Channel.CreateBounded<InputSignal>(new BoundedChannelOptions(QueueCapacity)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });

    private readonly CancellationTokenSource _stopping = new();
    private Task? _worker;
    private int _order;
    private int _dropped;
    private int _focusQueued;
    private WindowSnapshot? _lastWindow;
    private string? _lastExcluded;
    private (ElementSnapshot Element, WindowSnapshot Window, string? Initial)? _editing;
    private (Guid StepId, DesktopEvent Event, PixelPoint Point, DateTimeOffset At, byte[]? Png)? _lastClick;

    public RecorderSession(IDesktop desktop, OfflineQueue queue, QueuedRecording recording, RecorderSettings settings, RedactionPolicy policy, TimeProvider time, ILogger logger)
    {
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        Recording = recording ?? throw new ArgumentNullException(nameof(recording));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        if (settings.CaptureMode == CaptureMode.Region && settings.CaptureRegion is null)
        {
            // DSK-03: without the region the person chose, a screenshot could show more than they meant to.
            throw new ArgumentException("A recording in region mode needs the region chosen when it starts.", nameof(settings));
        }

        _builder = new StepBuilder(policy ?? throw new ArgumentNullException(nameof(policy)), settings.ExcludedApps);
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public QueuedRecording Recording { get; private set; }

    public RecorderState State { get; private set; } = RecorderState.Idle;

    /// <summary>The longest gap between the two clicks of a double-click (the platform's setting).</summary>
    public TimeSpan DoubleClickTime { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How far apart the two clicks of a double-click may be, in physical pixels.</summary>
    public int DoubleClickDistance { get; init; } = 4;

    /// <summary>The recorder's own process: its windows, tray menu and indicator are never recorded.</summary>
    public int OwnProcessId { get; init; } = Environment.ProcessId;

    /// <summary>
    /// CAP-13 (ADR 0085): the name of the recorder's icon in the notification area (its tooltip). The icon is drawn by
    /// Explorer, not the recorder, so without this a click that opens the recorder's menu would be a step.
    /// </summary>
    public string? OwnTrayIcon { get; init; }

    /// <summary>Signals dropped because the worker fell behind.</summary>
    public int Dropped => Volatile.Read(ref _dropped);

    public event EventHandler<StepRecorded>? StepRecorded;

    public void Start()
    {
        if (_worker is not null)
        {
            throw new InvalidOperationException("The recording has already started.");
        }

        State = RecorderState.Recording;
        _lastWindow = _desktop.ForegroundWindow();
        _worker = Task.Run(() => RunAsync(_stopping.Token));

        // DSK-02: a text control that already has the keyboard is followed as if focus had just reached it.
        Post(new FocusSignal(_time.GetUtcNow()));
    }

    public void Pause()
    {
        if (State == RecorderState.Recording)
        {
            State = RecorderState.Paused;
        }
    }

    public void Resume()
    {
        if (State == RecorderState.Paused)
        {
            State = RecorderState.Recording;
            _lastWindow = null;
            _editing = null;
            Post(new FocusSignal(_time.GetUtcNow()));
        }
    }

    /// <summary>
    /// From a hook callback or a hotkey: queues what happened and returns at once. False when the recorder is paused or
    /// stopped, or the queue is full (the signal is dropped).
    /// </summary>
    public bool Post(InputSignal signal)
    {
        if (State != RecorderState.Recording)
        {
            return false;
        }

        // DSK-02: the focus moves often (each item the arrow keys pass in a list). One focus signal waiting is enough,
        // since the worker asks where the focus is when it gets to it; the others are not queued.
        var focus = signal is FocusSignal;
        if (focus && Interlocked.Exchange(ref _focusQueued, 1) == 1)
        {
            return true;
        }

        if (_signals.Writer.TryWrite(signal))
        {
            return true;
        }

        if (focus)
        {
            Volatile.Write(ref _focusQueued, 0);
        }

        Interlocked.Increment(ref _dropped);
        return false;
    }

    /// <summary>Stops recording: handles what is still queued, reads the control being typed into, and marks the recording finished.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (State == RecorderState.Idle)
        {
            return;
        }

        State = RecorderState.Idle;
        _signals.Writer.TryComplete();
        if (_worker is not null)
        {
            await _worker.WaitAsync(cancellationToken);
        }

        await FinishEditingAsync(null, cancellationToken);
        Recording = Recording with { StoppedUtc = _time.GetUtcNow() };
        await _queue.UpdateAsync(Recording, cancellationToken);
    }

    /// <summary>Removes a step the person does not want, from the preview.</summary>
    public Task DeleteStepAsync(Guid stepId, CancellationToken cancellationToken = default) =>
        _queue.DeleteStepAsync(Recording.ClientId, stepId, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        _signals.Writer.TryComplete();
        await _stopping.CancelAsync();
        if (_worker is not null)
        {
            try
            {
                await _worker;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stopping.Dispose();
    }

    /// <summary>Handles one signal; the worker calls it, and tests call it directly.</summary>
    internal async Task HandleAsync(InputSignal signal, CancellationToken cancellationToken)
    {
        switch (signal)
        {
            case MouseSignal mouse:
                await OnMouseAsync(mouse, cancellationToken);
                break;
            case ShortcutSignal shortcut:
                await OnShortcutAsync(shortcut, cancellationToken);
                break;
            case ForegroundSignal foreground:
                await OnForegroundAsync(foreground, cancellationToken);
                break;
            case FocusSignal:
                await OnFocusAsync(cancellationToken);
                break;
            case ScreenshotSignal screenshot:
                await OnScreenshotAsync(screenshot, cancellationToken);
                break;
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        await foreach (var signal in _signals.Reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                await HandleAsync(signal, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // One step that cannot be made (a window that closed, a capture that failed) must not end the recording.
                LogStepFailed(_logger, e.GetType().Name, e);
            }
        }
    }

    private async Task OnMouseAsync(MouseSignal mouse, CancellationToken cancellationToken)
    {
        if (_desktop.WindowAt(mouse.Point) is not { } window || window.ProcessId == OwnProcessId)
        {
            return;
        }

        if (await ExcludedAsync(window, mouse.At, cancellationToken))
        {
            return;
        }

        // A second click on the same spot soon after the first makes the first a double-click (the same step, sent again).
        if (mouse.Button == MouseButton.Left && _lastClick is { } last && mouse.At - last.At <= DoubleClickTime
            && Math.Abs(mouse.Point.X - last.Point.X) <= DoubleClickDistance && Math.Abs(mouse.Point.Y - last.Point.Y) <= DoubleClickDistance)
        {
            _lastClick = null;
            await SaveAsync(last.StepId, last.Event with { Type = EventTypes.DoubleClick }, last.Png, cancellationToken);
            return;
        }

        var (area, png) = await CaptureAsync(window, mouse.Point, cancellationToken);
        var element = await _desktop.ElementAtAsync(mouse.Point, cancellationToken);
        if (IsOwnTrayIcon(window, element))
        {
            return;
        }

        await FinishEditingAsync(element, cancellationToken);
        await SwitchedAsync(window, mouse.At, withStep: false, cancellationToken);

        var click = _builder.Click(NextOrder(), mouse.At, window, element, mouse.Point, area);
        var stepId = await SaveAsync(Guid.CreateVersion7(mouse.At), click, png, cancellationToken);
        _lastClick = mouse.Button == MouseButton.Left ? (stepId, click, mouse.Point, mouse.At, png) : null;

        if (element is null)
        {
            return;
        }

        if (ControlTypes.Toggles(element.ControlType))
        {
            await Task.Delay(ToggleDelay, _time, cancellationToken);
            if (await _desktop.ReadToggleAsync(element, cancellationToken) is { } on)
            {
                await SaveAsync(Guid.CreateVersion7(_time.GetUtcNow()), _builder.Check(NextOrder(), _time.GetUtcNow(), window, element, on, area), null, cancellationToken);
            }
        }
        else
        {
            await StartEditingAsync(element, window, cancellationToken);
        }
    }

    private async Task OnShortcutAsync(ShortcutSignal shortcut, CancellationToken cancellationToken)
    {
        if (_desktop.ForegroundWindow() is not { } window || window.ProcessId == OwnProcessId || await ExcludedAsync(window, shortcut.At, cancellationToken))
        {
            return;
        }

        var focused = await _desktop.FocusedElementAsync(cancellationToken);
        if (ShortcutFilter.MovesFocus(shortcut.Keys) && (_editing is not null || IsTextControl(focused)))
        {
            // DSK-02: Tab, Shift+Tab and Enter in a text control are part of filling it in, not steps (as for the extension),
            // but they move on from it. What was typed is read now. The program may not have moved the focus yet, so the text
            // control that has it (the next one, or the same one after Enter in a text of several lines) is followed from
            // here, and the focus signal that follows settles where the focus went. A password control just left is not
            // followed again: its value cannot be compared, so leaving it a second time would be a second password step.
            _lastClick = null;
            var left = _editing?.Element;
            await FinishEditingAsync(null, cancellationToken);
            if (!(focused is { IsPassword: true } && focused.SameControlAs(left)))
            {
                await StartEditingAsync(focused, window, cancellationToken);
            }

            return;
        }

        if (!ShortcutFilter.Keep(shortcut.Keys, focused, [_settings.StartStopHotkey, _settings.PauseHotkey, _settings.ScreenshotHotkey]))
        {
            return;
        }

        var (area, png) = await CaptureAsync(window, focused?.Bounds.Center ?? window.Frame.Center, focused?.Bounds ?? window.Frame, cancellationToken);
        await FinishEditingAsync(focused, cancellationToken);
        _lastClick = null;
        await SaveAsync(Guid.CreateVersion7(shortcut.At), _builder.KeyPress(NextOrder(), shortcut.At, window, focused, shortcut.Keys, area), png, cancellationToken);
    }

    private async Task OnForegroundAsync(ForegroundSignal foreground, CancellationToken cancellationToken)
    {
        if (_desktop.ForegroundWindow() is not { } window || window.ProcessId == OwnProcessId || await ExcludedAsync(window, foreground.At, cancellationToken))
        {
            return;
        }

        await SwitchedAsync(window, foreground.At, withStep: true, cancellationToken);
    }

    /// <summary>
    /// DSK-02: the keyboard focus moved. The text control it left is read (as when a click leaves it), and a text control
    /// it reached is followed from now on, as a click into it would be. Nothing is read in an excluded app or the
    /// recorder's own windows; an excluded app's "Used" step comes from the switch to it or a click in it.
    /// </summary>
    private async Task OnFocusAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _focusQueued, 0);
        if (_desktop.ForegroundWindow() is not { } window || window.ProcessId == OwnProcessId || _builder.IsExcluded(window))
        {
            return;
        }

        var focused = await _desktop.FocusedElementAsync(cancellationToken);
        if (focused is { ProcessId: var process } && process == OwnProcessId)
        {
            return;
        }

        await FinishEditingAsync(focused, cancellationToken);
        await StartEditingAsync(focused, window, cancellationToken);
    }

    private async Task OnScreenshotAsync(ScreenshotSignal screenshot, CancellationToken cancellationToken)
    {
        if (_desktop.ForegroundWindow() is not { } window || window.ProcessId == OwnProcessId || await ExcludedAsync(window, screenshot.At, cancellationToken))
        {
            return;
        }

        // DSK-03: in region mode the screenshot hotkey always takes the region.
        var (area, png) = await CaptureAsync(window, window.Frame.Center, _settings.CaptureRegion?.Bounds ?? window.Frame, cancellationToken);
        _lastClick = null;
        await SaveAsync(Guid.CreateVersion7(screenshot.At), _builder.Screenshot(NextOrder(), screenshot.At, window, area), png, cancellationToken);
    }

    /// <summary>DSK-07: in an excluded app, nothing is captured or read; the first event there becomes "Used <i>app</i>".</summary>
    private async Task<bool> ExcludedAsync(WindowSnapshot window, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (!_builder.IsExcluded(window))
        {
            _lastExcluded = null;
            return false;
        }

        _lastClick = null;
        await FinishEditingAsync(null, cancellationToken);
        if (!string.Equals(_lastExcluded, window.ProcessName, StringComparison.OrdinalIgnoreCase))
        {
            _lastExcluded = window.ProcessName;
            await SaveAsync(Guid.CreateVersion7(at), StepBuilder.ExcludedApp(NextOrder(), at, window), null, cancellationToken);
        }

        _lastWindow = window;
        return true;
    }

    /// <summary>DSK-01: a step when another window comes to the front; a click into it needs none of its own.</summary>
    private async Task SwitchedAsync(WindowSnapshot window, DateTimeOffset at, bool withStep, CancellationToken cancellationToken)
    {
        var previous = _lastWindow;
        _lastWindow = window;
        if (!withStep || previous?.Handle == window.Handle)
        {
            return;
        }

        // A control of another window is left; one of this window may already be followed (its focus signal came first).
        if (_editing is { } editing && editing.Window.Handle != window.Handle)
        {
            await FinishEditingAsync(null, cancellationToken);
        }

        _lastClick = null;
        var (area, png) = await CaptureAsync(window, window.Frame.Center, window.Frame, cancellationToken);
        await SaveAsync(Guid.CreateVersion7(at), _builder.SwitchWindow(NextOrder(), at, window, area), png, cancellationToken);
    }

    /// <summary>
    /// DSK-02: follows <paramref name="element"/> when it is a text control not followed yet: its value now is kept, to
    /// compare with its value when focus leaves it. A password control's value is never read.
    /// </summary>
    private async Task StartEditingAsync(ElementSnapshot? element, WindowSnapshot window, CancellationToken cancellationToken)
    {
        if (!IsTextControl(element) || (_editing?.Element.SameControlAs(element) ?? false))
        {
            return;
        }

        var initial = element.IsPassword ? null : await _desktop.ReadValueAsync(element, cancellationToken);
        _editing = (element, window, initial);
    }

    /// <summary>
    /// DSK-02: when focus leaves the control being typed into, its new value becomes an input or select step. A password
    /// control's value is never read: leaving it is a masked input step (PRV-01).
    /// </summary>
    private async Task FinishEditingAsync(ElementSnapshot? next, CancellationToken cancellationToken)
    {
        if (_editing is not { } editing || editing.Element.SameControlAs(next))
        {
            return;
        }

        _editing = null;
        var element = editing.Element;
        var now = _time.GetUtcNow();
        var area = AreaFor(editing.Window, element.Bounds.Center, element.Bounds);
        if (element.IsPassword)
        {
            // Whether anything was typed cannot be known without reading keys, which the recorder never does: the step
            // says a password was entered here, and the person deletes it in the preview if none was.
            await SaveAsync(Guid.CreateVersion7(now), _builder.SecretInput(NextOrder(), now, editing.Window, element, area), null, cancellationToken);
            return;
        }

        var value = await _desktop.ReadValueAsync(element, cancellationToken);
        if (value is null || string.Equals(value, editing.Initial, StringComparison.Ordinal))
        {
            return;
        }

        var step = element.ControlType == "ComboBox"
            ? _builder.Select(NextOrder(), now, editing.Window, element, value, area)
            : _builder.Input(NextOrder(), now, editing.Window, element, value, area);
        await SaveAsync(Guid.CreateVersion7(now), step, null, cancellationToken);
    }

    /// <summary>
    /// DSK-03: the part of the screen a step's screenshot shows: the window, the monitor of <paramref name="point"/>, or the
    /// region chosen at the start. In region mode a step whose <paramref name="about"/> (the click when not given, the
    /// control or the window) is wholly outside the region gets no screenshot and no highlight, but is still a step.
    /// </summary>
    private CaptureArea? AreaFor(WindowSnapshot window, PixelPoint point, PixelRect? about = null)
    {
        var monitors = _desktop.Monitors();
        return _settings.CaptureMode switch
        {
            CaptureMode.Window => CaptureGeometry.ForWindow(monitors, window.Frame),
            CaptureMode.Region when _settings.CaptureRegion is { } region => CaptureGeometry.ForRegion(monitors, region.Bounds, about ?? PixelRect.At(point)),
            CaptureMode.Region => null,
            _ => CaptureGeometry.ForMonitor(monitors, point),
        };
    }

    /// <summary>The screenshot, cut to the capture mode and blurred where redaction says, as the PNG a step keeps.</summary>
    private Task<(CaptureArea? Area, byte[]? Png)> CaptureAsync(WindowSnapshot window, PixelPoint point, CancellationToken cancellationToken) =>
        CaptureAsync(window, point, null, cancellationToken);

    private async Task<(CaptureArea? Area, byte[]? Png)> CaptureAsync(WindowSnapshot window, PixelPoint point, PixelRect? about, CancellationToken cancellationToken)
    {
        if (AreaFor(window, point, about) is not { } area || await _desktop.CaptureAsync(area, window, cancellationToken) is not { } frame)
        {
            return (null, null);
        }

        var crop = CaptureGeometry.CropWithin(frame.ScreenBounds, area.Bounds);
        if (crop is null)
        {
            return (null, null);
        }

        // The image shows exactly the part of the area the frame had.
        var shown = area with { Bounds = crop.Value.Offset(frame.ScreenBounds.X, frame.ScreenBounds.Y) };

        // DSK-07: a screenshot of the screen (a monitor, a region, or a window copied from the screen) can show an
        // excluded app's window beside or over the one the step is in: it is blacked out where it shows.
        var excluded = frame.WindowOnly ? [] : ExcludedWindowMask.Regions(shown, _desktop.WindowsOver(shown.Bounds), _settings.ExcludedApps);
        var text = _builder.Policy.NeedsScreenText
            ? await _desktop.ScreenTextAsync(shown, window, _builder.Policy, _settings.ExcludedApps, cancellationToken)
            : ScreenTextResult.Empty;
        var blur = RedactionPlanner.BlurRegions(shown, text.Texts, _builder.Policy, text.Complete);
        if (_builder.Policy.IsWindowHidden(window.Title) && shown.ToImage(window.Frame) is { } hidden)
        {
            blur = [.. blur, hidden];
        }

        return (shown, StepImage.FromBgra(frame.Pixels, frame.Width, frame.Height, frame.RowPitch, crop.Value, blur, excluded));
    }

    private async Task<Guid> SaveAsync(Guid stepId, DesktopEvent @event, byte[]? png, CancellationToken cancellationToken)
    {
        var step = new QueuedStep { Id = stepId, Event = @event };
        await _queue.AddStepAsync(Recording.ClientId, step, png, cancellationToken);
        StepRecorded?.Invoke(this, new StepRecorded(Recording.ClientId, step with { ImageBytes = png?.LongLength }, png));
        return stepId;
    }

    private int NextOrder() => Interlocked.Increment(ref _order);

    /// <summary>CAP-13: the recorder's own icon in Explorer's notification area (or the overflow of hidden icons).</summary>
    private bool IsOwnTrayIcon(WindowSnapshot window, ElementSnapshot? element) =>
        OwnTrayIcon is { Length: > 0 } icon
        && string.Equals(element?.Name, icon, StringComparison.Ordinal)
        && string.Equals(ExcludedApps.ProcessName(window.ProcessName), "explorer", StringComparison.OrdinalIgnoreCase);

    /// <summary>A control a person types into: a text box, a document, an editable list, or any password control.</summary>
    private static bool IsTextControl([NotNullWhen(true)] ElementSnapshot? element) =>
        element is not null && (ControlTypes.TakesText(element.ControlType) || element.IsPassword);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A step could not be recorded ({Error}).")]
    private static partial void LogStepFailed(ILogger logger, string error, Exception exception);
}
