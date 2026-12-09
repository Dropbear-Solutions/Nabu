using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Queue;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Core.Settings;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// DSK-01, DSK-02, DSK-05, DSK-07 (ADR 0068): what a recording keeps for what happened on the screen. The hooks only post
/// signals; the worker takes the screenshot first, then reads UI Automation, and typed text only when a control loses
/// focus. Nothing of a password or of an excluded app is kept or even captured.
/// </summary>
public sealed class RecorderSessionTests : IAsyncDisposable
{
    private const string Secret = "Session-Secret-5d0a";

    private static readonly MonitorInfo Monitor = new(new PixelRect(0, 0, 1920, 1080), 144, IsPrimary: true);
    private static readonly WindowSnapshot TestApp = new(10, 100, "Nabu.Recorder.TestApp.exe", "Nabu test app", "Sign in", new PixelRect(300, 150, 900, 700), 1.5);
    private static readonly WindowSnapshot Notepad = new(20, 200, "notepad.exe", "Notepad", "Untitled - Notepad", new PixelRect(100, 100, 1000, 800), 1.5);
    private static readonly WindowSnapshot KeePass = new(30, 300, "KeePassXC.exe", "KeePassXC", $"{Secret}.kdbx - KeePassXC", new PixelRect(0, 0, 800, 600), 1.5);
    private static readonly ElementSnapshot UserName = new("User name", "Edit", "UserNameBox", "TextBox", false, new PixelRect(400, 250, 300, 40));
    private static readonly ElementSnapshot Password = new("Password", "Edit", "PasswordBox", "PasswordBox", true, new PixelRect(400, 320, 300, 40));
    private static readonly ElementSnapshot Remember = new("Remember me", "CheckBox", "RememberCheck", "CheckBox", false, new PixelRect(400, 390, 200, 30));
    private static readonly ElementSnapshot SignIn = new("Sign in", "Button", "SignInButton", "Button", false, new PixelRect(400, 450, 150, 45));

    private readonly string _root = Directory.CreateTempSubdirectory("nabu-session-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeDesktop _desktop = new();
    private readonly OfflineQueue _queue;
    private RecorderSession? _session;

    public RecorderSessionTests()
    {
        _queue = new OfflineQueue(_root);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Clicks_and_what_was_typed_become_steps_with_screenshots_and_a_password_never_does()
    {
        var session = await StartAsync();
        _desktop.Values[UserName] = "ada";
        _desktop.Values[Password] = Secret;

        await ClickAsync(session, UserName, at: 1);
        _desktop.Values[UserName] = "ada.lovelace";
        await ClickAsync(session, Password, at: 3);
        await ClickAsync(session, SignIn, at: 5);

        var steps = await StepsAsync(session);
        steps.Select(s => (s.Event.Type, s.Event.Control?.Name, s.Event.Value)).Should().Equal(
            (EventTypes.Click, "User name", null),
            (EventTypes.Input, "User name", "ada.lovelace"),
            (EventTypes.Click, "Password", null),
            (EventTypes.Click, "Sign in", null));
        steps.Where(s => s.Event.Type == EventTypes.Click).Should().AllSatisfy(s => s.ImageBytes.Should().BeGreaterThan(0));
        _desktop.ValueReads.Should().NotContain(Password, "a password control's value is never read");
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Should().NotContain(f => File.ReadAllText(f).Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_screenshot_is_taken_before_UI_Automation_is_asked()
    {
        var session = await StartAsync();

        await ClickAsync(session, SignIn, at: 1);

        _desktop.Log.Should().StartWith(["capture", "elementAt"]);
    }

    [Fact]
    public async Task A_check_box_click_records_its_new_state_and_a_second_click_on_the_spot_is_a_double_click()
    {
        var session = await StartAsync();
        _desktop.Toggles[Remember] = true;

        var check = session.HandleAsync(Mouse(Remember, 1), Ct);
        await AdvanceUntilAsync(check);
        await ClickAsync(session, SignIn, at: 3);
        await ClickAsync(session, SignIn, at: 3.2);

        var steps = await StepsAsync(session);
        steps.Select(s => (s.Event.Type, s.Event.Control?.Name, s.Event.Checked)).Should().Equal(
            (EventTypes.Click, "Remember me", null),
            (EventTypes.Check, "Remember me", true),
            (EventTypes.DoubleClick, "Sign in", null));
    }

    [Fact]
    public async Task DSK_07_an_excluded_app_becomes_one_used_step_and_is_never_captured_or_read()
    {
        var session = await StartAsync();
        _desktop.Foreground = KeePass;
        _desktop.Windows[KeePass.Handle] = KeePass;

        await session.HandleAsync(new ForegroundSignal(At(1)), Ct);
        await session.HandleAsync(new MouseSignal(At(2), new PixelPoint(50, 50), MouseButton.Left), Ct);
        await session.HandleAsync(new ShortcutSignal(At(3), new KeyChord { Key = "C", Ctrl = true }), Ct);

        var step = (await StepsAsync(session)).Should().ContainSingle().Subject;
        (step.Event.Type, step.Event.App.Name, step.Event.App.WindowTitle, step.ImageBytes).Should().Be((EventTypes.ExcludedApp, "KeePassXC", null, null));
        _desktop.Log.Should().NotContain(["capture", "elementAt", "focused"]);
    }

    [Fact]
    public async Task A_window_coming_to_the_front_is_a_step_and_shortcuts_follow_the_filter()
    {
        var session = await StartAsync();
        _desktop.Foreground = Notepad;
        _desktop.Focused = new ElementSnapshot("Text editor", "Document", "15", "Edit", false, new PixelRect(110, 160, 980, 700));

        await session.HandleAsync(new ForegroundSignal(At(1)), Ct);
        await session.HandleAsync(new ShortcutSignal(At(2), new KeyChord { Key = "S", Ctrl = true }), Ct);
        await session.HandleAsync(new ShortcutSignal(At(3), new KeyChord { Key = "V", Ctrl = true }), Ct);
        await session.HandleAsync(new ShortcutSignal(At(4), new KeyChord { Key = "F9", Ctrl = true, Shift = true }), Ct);
        await session.HandleAsync(new ScreenshotSignal(At(5)), Ct);

        (await StepsAsync(session)).Select(s => (s.Event.Type, s.Event.App.Name, s.Event.Keys?.Key)).Should().Equal(
            (EventTypes.SwitchWindow, "Notepad", null),
            (EventTypes.KeyPress, "Notepad", "S"),
            (EventTypes.Screenshot, "Notepad", null));
    }

    [Fact]
    public async Task Hooks_post_and_return_at_once_and_nothing_is_posted_while_paused()
    {
        var session = await StartAsync(run: true);

        session.Pause();
        session.Post(new MouseSignal(At(1), SignIn.Bounds.Center, MouseButton.Left)).Should().BeFalse();
        session.Resume();
        session.Post(new MouseSignal(At(2), SignIn.Bounds.Center, MouseButton.Left)).Should().BeTrue();
        await session.StopAsync(Ct);

        (await _queue.GetAsync(session.Recording.ClientId, Ct))!.IsStopped.Should().BeTrue();
        (await StepsAsync(session)).Should().ContainSingle().Which.Event.Control!.Name.Should().Be("Sign in");
        session.Post(new MouseSignal(At(3), SignIn.Bounds.Center, MouseButton.Left)).Should().BeFalse("the recording has stopped");
    }

    [Fact]
    public async Task What_was_being_typed_is_kept_when_the_recording_stops()
    {
        var session = await StartAsync(run: true);
        _desktop.Values[UserName] = string.Empty;

        session.Post(new MouseSignal(At(1), UserName.Bounds.Center, MouseButton.Left));
        await WaitForValueReadAsync();
        _desktop.Values[UserName] = "grace";
        await session.StopAsync(Ct);

        (await StepsAsync(session)).Select(s => (s.Event.Type, s.Event.Value)).Should().Equal((EventTypes.Click, null), (EventTypes.Input, "grace"));
    }

    [Fact]
    public async Task Screenshots_are_blurred_where_the_workspace_says_before_they_are_kept()
    {
        var session = await StartAsync(policy: new RedactionPolicy { ControlNames = ["UserNameBox"] });
        _desktop.ScreenText = [new ScreenText(UserName.Bounds, ScreenTextKind.Control, UserName.Name, AutomationId: UserName.AutomationId)];

        await ClickAsync(session, SignIn, at: 1);

        _desktop.Log.Should().Contain("screenText");
        var png = await _queue.ImageAsync(session.Recording.ClientId, (await StepsAsync(session))[0].Id, Ct);
        using var image = SkiaSharp.SKBitmap.Decode(png);
        var inside = image.GetPixel(UserName.Bounds.Center.X - TestApp.Frame.X, UserName.Bounds.Center.Y - TestApp.Frame.Y);
        var outside = image.GetPixel(10, 10);
        outside.Should().Be(FakeDesktop.Background);
        inside.Should().NotBe(FakeDesktop.Text, "the control's pixels were blurred");
    }

    [Fact]
    public async Task DSK_03_in_region_mode_a_click_inside_shows_the_region_and_a_click_outside_is_a_step_without_a_screenshot()
    {
        // The region holds the user name box (400, 250, 300 x 40) but not the sign-in button (400, 450).
        var region = new CaptureArea(CaptureMode.Region, new PixelRect(350, 200, 500, 200), 1.5);
        var session = await StartAsync(settings: RegionSettings(region));

        await ClickAsync(session, UserName, at: 1);
        await ClickAsync(session, SignIn, at: 3);
        await session.HandleAsync(new ScreenshotSignal(At(5)), Ct);

        var steps = await StepsAsync(session);
        steps.Select(s => (s.Event.Type, s.Event.Control?.Name)).Should().Equal(
            (EventTypes.Click, "User name"), (EventTypes.Click, "Sign in"), (EventTypes.Screenshot, null));

        var inside = steps[0];
        (inside.Event.Viewport, inside.Event.Point, inside.Event.Capture!.Mode, inside.Event.Capture.Scale).Should().Be(
            (new SizeInfo(500, 200), new PointInfo(200, 70), "region", 1.5));
        inside.Event.Control!.BoundingBox.Should().Be(new RectInfo(50, 50, 300, 40));
        using (var image = SkiaSharp.SKBitmap.Decode(await _queue.ImageAsync(session.Recording.ClientId, inside.Id, Ct)))
        {
            (image.Width, image.Height).Should().Be((500, 200), "the screenshot is the region");
        }

        var outside = steps[1];
        (outside.ImageBytes, outside.Event.Viewport, outside.Event.Point, outside.Event.Capture, outside.Event.Control!.BoundingBox).Should().Be(
            ((long?)null, (SizeInfo?)null, (PointInfo?)null, (CaptureInfo?)null, (RectInfo?)null));
        (await _queue.ImageAsync(session.Recording.ClientId, outside.Id, Ct)).Should().BeNull();

        steps[2].Event.Viewport.Should().Be(new SizeInfo(500, 200), "the screenshot hotkey always takes the region");
    }

    [Fact]
    public async Task DSK_03_a_recording_in_region_mode_does_not_start_without_the_region()
    {
        var recording = await _queue.CreateAsync(new Uri("https://nabu.example.com/"), null, _time.GetUtcNow(), Ct);

        var start = () => new RecorderSession(_desktop, _queue, recording, RegionSettings(null), RedactionPolicy.None, _time, NullLogger.Instance);

        start.Should().Throw<ArgumentException>();
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            await _session.DisposeAsync();
        }

        _queue.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static DateTimeOffset At(double seconds) => new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero).AddSeconds(seconds);

    private static MouseSignal Mouse(ElementSnapshot element, double at) => new(At(at), element.Bounds.Center, MouseButton.Left);

    private static RecorderSettings RegionSettings(CaptureArea? region) =>
        SettingsMerge.Merge(null, null, new SettingValues { CaptureMode = CaptureMode.Region }) with { CaptureRegion = region };

    private async Task<RecorderSession> StartAsync(bool run = false, RedactionPolicy? policy = null, RecorderSettings? settings = null)
    {
        _desktop.Foreground = TestApp;
        _desktop.Windows[TestApp.Handle] = TestApp;
        foreach (var element in new[] { UserName, Password, Remember, SignIn })
        {
            _desktop.Elements.Add(element);
        }

        var recording = await _queue.CreateAsync(new Uri("https://nabu.example.com/"), null, _time.GetUtcNow(), Ct);
        settings ??= SettingsMerge.Merge(null, null, null);
        _session = new RecorderSession(_desktop, _queue, recording, settings, policy ?? RedactionPolicy.None, _time, NullLogger.Instance);
        if (run)
        {
            _session.Start();
        }

        return _session;
    }

    private static async Task ClickAsync(RecorderSession session, ElementSnapshot element, double at) => await session.HandleAsync(Mouse(element, at), Ct);

    private async Task<IReadOnlyList<QueuedStep>> StepsAsync(RecorderSession session) => await _queue.StepsAsync(session.Recording.ClientId, Ct);

    private async Task AdvanceUntilAsync(Task task)
    {
        while (!task.IsCompleted)
        {
            _time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(5, Ct);
        }

        await task;
    }

    /// <summary>Waits until the worker has read the value a control had when it was clicked.</summary>
    private async Task WaitForValueReadAsync()
    {
        for (var i = 0; i < 500 && _desktop.ValueReads.Count == 0; i++)
        {
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>A screen with the test app's window and controls, drawn as dark text on a light background.</summary>
    private sealed class FakeDesktop : IDesktop
    {
        public static readonly SkiaSharp.SKColor Background = new(0xF0, 0xF0, 0xF0, 0xFF);
        public static readonly SkiaSharp.SKColor Text = new(0x10, 0x10, 0x10, 0xFF);

        public WindowSnapshot? Foreground { get; set; }

        public Dictionary<nint, WindowSnapshot> Windows { get; } = [];

        public List<ElementSnapshot> Elements { get; } = [];

        public ElementSnapshot? Focused { get; set; }

        public Dictionary<ElementSnapshot, string> Values { get; } = [];

        public Dictionary<ElementSnapshot, bool> Toggles { get; } = [];

        public List<ElementSnapshot> ValueReads { get; } = [];

        public IReadOnlyList<ScreenText> ScreenText { get; set; } = [];

        public List<string> Log { get; } = [];

        public IReadOnlyList<MonitorInfo> Monitors() => [Monitor];

        public WindowSnapshot? ForegroundWindow() => Foreground;

        public WindowSnapshot? WindowAt(PixelPoint point) => Windows.Values.FirstOrDefault(w => w == Foreground && w.Frame.Contains(point)) ?? Windows.Values.FirstOrDefault(w => w.Frame.Contains(point));

        public Task<ElementSnapshot?> ElementAtAsync(PixelPoint point, CancellationToken cancellationToken)
        {
            Log.Add("elementAt");
            var element = Elements.FirstOrDefault(e => e.Bounds.Contains(point));
            Focused = element ?? Focused;
            return Task.FromResult(element);
        }

        public Task<ElementSnapshot?> FocusedElementAsync(CancellationToken cancellationToken)
        {
            Log.Add("focused");
            return Task.FromResult(Focused);
        }

        public Task<string?> ReadValueAsync(ElementSnapshot element, CancellationToken cancellationToken)
        {
            ValueReads.Add(element);
            return Task.FromResult(element.IsPassword ? null : Values.GetValueOrDefault(element));
        }

        public Task<bool?> ReadToggleAsync(ElementSnapshot element, CancellationToken cancellationToken) =>
            Task.FromResult(Toggles.TryGetValue(element, out var on) ? on : (bool?)null);

        public Task<ScreenTextResult> ScreenTextAsync(CaptureArea area, WindowSnapshot window, RedactionPolicy policy, CancellationToken cancellationToken)
        {
            Log.Add("screenText");
            return Task.FromResult(new ScreenTextResult(ScreenText, Complete: true));
        }

        public Task<CapturedFrame?> CaptureAsync(CaptureArea area, WindowSnapshot window, CancellationToken cancellationToken)
        {
            Log.Add("capture");
            var bounds = Monitor.Bounds;
            var pitch = bounds.Width * 4;
            var pixels = new byte[pitch * bounds.Height];
            for (var y = 0; y < bounds.Height; y++)
            {
                for (var x = 0; x < bounds.Width; x++)
                {
                    var color = Elements.Exists(e => e.Bounds.Contains(new PixelPoint(x, y))) ? Text : Background;
                    var offset = (y * pitch) + (x * 4);
                    (pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]) = (color.Blue, color.Green, color.Red, 255);
                }
            }

            return Task.FromResult<CapturedFrame?>(new CapturedFrame(pixels, bounds.Width, bounds.Height, pitch, bounds));
        }
    }
}
