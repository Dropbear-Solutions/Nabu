using System.Buffers.Binary;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Properties;
using Nabu.Recorder.Core.Queue;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Core.Settings;
using Nabu.Recorder.Windows.Desktop;
using Nabu.Recorder.Windows.Input;
using Nabu.Recorder.Windows.Policy;

namespace Nabu.Recorder.UiTests;

/// <summary>
/// DSK-01 to DSK-04, DSK-07, CAP-13, WP-18 (ADR 0068, ADR 0082): the recorder with the real hooks, UI Automation and
/// capture, against the WPF test app and Notepad. A click must land within four physical pixels of the control's centre
/// in the screenshot, at whatever scale the monitor has; run the suite at 100 %, 150 % and 200 % to cover each
/// (docs/desktop-recorder.md, "Every scale").
/// </summary>
[Trait("Category", "Desktop")]
public sealed class RecorderUiTests : IAsyncLifetime
{
    private const int Tolerance = 4;
    private const string Password = "SECRET9";

    /// <summary>The test app's program name, as an excluded app is written in settings and policy.</summary>
    private const string TestAppProgram = "Nabu.Recorder.TestApp";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nabu-ui-" + Guid.NewGuid().ToString("N"));
    private WindowsDesktop? _desktop;

    public ValueTask InitializeAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            DisplaySettings.UsePerMonitorV2();
            _desktop = new WindowsDesktop();
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _desktop?.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_recording_of_the_test_app_describes_its_controls_and_never_keeps_the_password()
    {
        TestDesktop.RequireWindows();
        using var app = await TestDesktop.StartAppAsync();

        var (queue, recording, steps) = await RecordAsync(app, async () =>
        {
            await TestDesktop.ClickAsync(await CentreAsync(app, "FileName"));
            await TestDesktop.TypeAsync("REPORT");
            await TestDesktop.ClickAsync(await CentreAsync(app, "Password"));
            await TestDesktop.TypeAsync(Password);
            await TestDesktop.ClickAsync(await CentreAsync(app, "Remember"));
            await TestDesktop.ClickAsync(await CentreAsync(app, "SignIn"));
        });

        using (queue)
        {
            var events = steps.Select(s => s.Event).ToList();
            events.Should().Contain(e => e.Type == EventTypes.Input && e.Value == "report" && e.Control!.Name == "File name:");
            events.Should().Contain(e => e.Type == EventTypes.Input && e.Control!.IsPassword && e.Masked && e.Value == null);
            events.Should().Contain(e => e.Type == EventTypes.Check && e.Checked == true && e.Control!.Name == "Remember me");
            var signIn = events.Single(e => e.Type == EventTypes.Click && e.Control!.Name == "Sign in");
            (signIn.Control!.ControlType, signIn.App.Name, signIn.App.WindowTitle).Should().Be(("Button", "Nabu test app", "Nabu test app"));

            foreach (var file in Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories))
            {
                (await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken)).Should().NotContainEquivalentOf(Password, "the password is never written to disk");
            }

            var image = await queue.ImageAsync(recording.ClientId, steps.Single(s => s.Event == signIn).Id, TestContext.Current.CancellationToken);
            image.Should().NotBeNull();
            PngSize(image!).Should().Be((signIn.Viewport!.Width, signIn.Viewport.Height), "the step's size is the screenshot's");
        }
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public async Task Clicks_land_within_four_pixels_of_the_control_at_every_scale(double scale)
    {
        TestDesktop.RequireWindows();
        using var app = await TestDesktop.StartAppAsync();
        var window = _desktop!.WindowAt((await CentreAsync(app, "SignIn")))!;

        // DSK-04: one run tests the scale the monitor is at; the others say so (skipped, with how to test them).
        TestDesktop.RequireScale(window.Scale, scale);

        await AssertClicksLandAsync(app, CaptureMode.Window);
        await AssertClicksLandAsync(app, CaptureMode.Monitor);
    }

    [Fact]
    [Trait("Category", "MultiMonitor")]
    public async Task Clicks_on_a_second_monitor_land_within_four_pixels()
    {
        TestDesktop.RequireWindows();
        var monitors = _desktop!.Monitors();
        Assert.SkipUnless(monitors.Count > 1, "This test needs a second monitor.");
        using var app = await TestDesktop.StartAppAsync();
        var second = monitors.First(m => !m.IsPrimary);
        TestDesktop.Move(app.Window, new PixelPoint(second.Bounds.X + 50, second.Bounds.Y + 50));
        await Task.Delay(500, TestContext.Current.CancellationToken);

        await AssertClicksLandAsync(app, CaptureMode.Window);
        await AssertClicksLandAsync(app, CaptureMode.Monitor);
    }

    [Fact]
    public async Task The_keyboard_hook_reports_shortcuts_and_never_text()
    {
        TestDesktop.RequireWindows();
        using var app = await TestDesktop.StartAppAsync();
        await TestDesktop.ClickAsync(await CentreAsync(app, "FileName"));
        var signals = new ConcurrentQueue<InputSignal>();
        using var hooks = new InputHooks();
        hooks.Record(signal =>
        {
            signals.Enqueue(signal);
            return true;
        });
        await Task.Delay(300, TestContext.Current.CancellationToken);

        await TestDesktop.TypeAsync("HELLO");
        await TestDesktop.ControlAsync('S');
        hooks.Record(null);

        var shortcuts = signals.OfType<ShortcutSignal>().ToList();
        shortcuts.Should().ContainSingle().Which.Keys.Should().Be(new KeyChord { Key = "S", Ctrl = true });
    }

    [Fact]
    public async Task The_recorders_own_windows_are_left_out_of_every_capture()
    {
        TestDesktop.RequireWindows();
        using var app = await TestDesktop.StartAppAsync("--exclude-from-capture");
        var window = _desktop!.WindowAt((await CentreAsync(app, "SignIn")))!;
        var area = CaptureGeometry.ForMonitor(_desktop.Monitors(), window.Frame.Center)!;

        var frame = await _desktop.CaptureAsync(area, window, TestContext.Current.CancellationToken);

        frame.Should().NotBeNull();
        var magenta = 0;
        var inside = window.Frame.Intersect(frame!.ScreenBounds).Offset(-frame.ScreenBounds.X, -frame.ScreenBounds.Y);
        for (var y = inside.Y; y < inside.Bottom; y += 4)
        {
            for (var x = inside.X; x < inside.Right; x += 4)
            {
                var i = (y * frame.RowPitch) + (x * 4);
                if (frame.Pixels[i] > 200 && frame.Pixels[i + 1] < 60 && frame.Pixels[i + 2] > 200)
                {
                    magenta++;
                }
            }
        }

        magenta.Should().BeLessThan((int)Math.Max(1, inside.Area / 16 / 100), "the excluded window does not show in the frame");
    }

    [Fact]
    public async Task DSK_03_the_region_picker_gives_the_dragged_rectangle_in_physical_pixels_and_is_gone_before_the_first_capture()
    {
        TestDesktop.RequireWindows();
        using var app = await TestDesktop.StartAppAsync();
        var window = _desktop!.WindowAt(await CentreAsync(app, "SignIn"))!;
        var frame = window.Frame;
        var from = new PixelPoint(frame.X + 10, frame.Y + 10);
        var to = new PixelPoint(frame.Right - 11, frame.Bottom - 11);

        var region = await PickAsync(null, () => TestDesktop.DragAsync(from, to));

        region.Should().NotBeNull("releasing the mouse takes the rectangle dragged");
        region!.Mode.Should().Be(CaptureMode.Region);
        region.Bounds.X.Should().BeCloseTo(from.X, 1);
        region.Bounds.Y.Should().BeCloseTo(from.Y, 1);
        region.Bounds.Width.Should().BeCloseTo(frame.Width - 20, 1, "both corner pixels are in the region");
        region.Bounds.Height.Should().BeCloseTo(frame.Height - 20, 1);
        region.Scale.Should().BeApproximately(window.Scale, 0.01, "the region keeps its monitor's scale");
        NativeWindows.TitledWindows().Should().NotContain(w => w.Title == Strings.RegionPickerTitle, "the picker has closed");
        TestDesktop.Foreground().Should().Be(app.Window, "the window that was at the front is given the front back");
    }

    [Fact]
    public async Task DSK_03_in_the_region_picker_Enter_keeps_the_region_shown_and_Esc_cancels()
    {
        TestDesktop.RequireWindows();
        using var app = await TestDesktop.StartAppAsync();
        var window = _desktop!.WindowAt(await CentreAsync(app, "SignIn"))!;
        var last = new PixelRect(window.Frame.X + 20, window.Frame.Y + 20, window.Frame.Width / 2, window.Frame.Height / 2);

        // A click (too small to be a region) gives the picker the keyboard, as it would for a person.
        var kept = await PickAsync(last, async () =>
        {
            await TestDesktop.ClickAsync(window.Frame.Center);
            await TestDesktop.KeyAsync(TestDesktop.Enter);
        });
        var cancelled = await PickAsync(last, async () =>
        {
            await TestDesktop.ClickAsync(window.Frame.Center);
            await TestDesktop.KeyAsync(TestDesktop.Escape);
        });

        kept.Should().NotBeNull();
        (kept!.Mode, kept.Bounds).Should().Be((CaptureMode.Region, last), "Enter keeps the region chosen last time");
        kept.Scale.Should().BeApproximately(window.Scale, 0.01);
        cancelled.Should().BeNull("Esc cancels, and the recording does not start");
    }

    [Fact]
    public async Task DSK_03_CAP_13_the_region_picker_is_never_in_a_screenshot()
    {
        TestDesktop.RequireWindows();
        using var app = await TestDesktop.StartAppAsync();
        var window = _desktop!.WindowAt(await CentreAsync(app, "SignIn"))!;
        var area = CaptureGeometry.ForWindow(_desktop.Monitors(), window.Frame)!;
        var before = await _desktop.CaptureAsync(area, window, TestContext.Current.CancellationToken);
        CapturedFrame? during = null;

        await PickAsync(null, async () =>
        {
            during = await _desktop.CaptureAsync(area, window, TestContext.Current.CancellationToken);
            await TestDesktop.ClickAsync(window.Frame.Center);
            await TestDesktop.KeyAsync(TestDesktop.Escape);
        });

        // The picker dims the screen by half; a screenshot taken under it must look as it did without it.
        before.Should().NotBeNull();
        during.Should().NotBeNull("the screenshot was taken while the picker showed");
        var brightness = Brightness(before!);
        Brightness(during!).Should().BeApproximately(brightness, brightness * 0.1, "the picker's dimmed window is left out of the capture");
    }

    [Fact]
    public async Task DSK_03_in_region_mode_a_click_inside_lands_within_four_pixels_and_a_click_outside_has_no_screenshot()
    {
        TestDesktop.RequireWindows();
        using var app = await TestDesktop.StartAppAsync();
        var ct = TestContext.Current.CancellationToken;
        var fileName = (await _desktop!.FindAsync(app.Window, "FileName", ct))!;
        var remember = (await _desktop.FindAsync(app.Window, "Remember", ct))!;
        var signIn = await CentreAsync(app, "SignIn");
        var frame = _desktop.WindowAt(fileName.Bounds.Center)!.Frame;

        // The top of the test app, down to just above "Remember me": the file name box is in it, the sign-in button is not.
        var region = CaptureGeometry.ChosenRegion(_desktop.Monitors(), PixelRect.FromEdges(frame.X, frame.Y, frame.Right, remember.Bounds.Y - 1));
        region.Should().NotBeNull("the top of the test app is big enough to be a region");
        var settings = SettingsMerge.Merge(null, null, new SettingValues { CaptureMode = CaptureMode.Region }) with { CaptureRegion = region };

        var (queue, recording, steps) = await RecordAsync(app, async () =>
        {
            await TestDesktop.ClickAsync(fileName.Bounds.Center);
            await TestDesktop.ClickAsync(signIn);
        }, settings: settings);

        using (queue)
        {
            var inside = steps.Single(s => s.Event.Type == EventTypes.Click && s.Event.Control?.AutomationId == "FileName");
            var point = region!.ToImage(fileName.Bounds.Center)!.Value;
            var box = region.ToImage(fileName.Bounds)!.Value;
            (inside.Event.Viewport, inside.Event.Capture!.Mode).Should().Be((new SizeInfo(region.Bounds.Width, region.Bounds.Height), "region"));
            inside.Event.Point!.X.Should().BeCloseTo(point.X, Tolerance);
            inside.Event.Point.Y.Should().BeCloseTo(point.Y, Tolerance);
            inside.Event.Control!.BoundingBox!.X.Should().BeCloseTo(box.X, Tolerance);
            inside.Event.Control.BoundingBox.Y.Should().BeCloseTo(box.Y, Tolerance);
            var image = await queue.ImageAsync(recording.ClientId, inside.Id, ct);
            PngSize(image!).Should().Be((region.Bounds.Width, region.Bounds.Height), "the screenshot is the region");

            var outside = steps.Single(s => s.Event.Type == EventTypes.Click && s.Event.Control?.AutomationId == "SignIn");
            outside.Event.Control!.Name.Should().Be("Sign in", "a click outside the region is still a step, named for its control");
            (outside.Event.Viewport, outside.Event.Point, outside.Event.Capture, outside.Event.Control.BoundingBox).Should().Be(
                ((SizeInfo?)null, (PointInfo?)null, (CaptureInfo?)null, (RectInfo?)null), "it has no screenshot to point into");
            (await queue.ImageAsync(recording.ClientId, outside.Id, ct)).Should().BeNull();
        }
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("policy")]
    public async Task DSK_07_WP_18_an_excluded_app_is_one_step_with_no_screenshot_and_is_never_looked_into(string excludedBy)
    {
        TestDesktop.RequireWindows();
        using var app = await TestDesktop.StartAppAsync();
        var settings = excludedBy == "settings"
            ? SettingsMerge.Merge(null, null, new SettingValues { ExcludedApps = [TestAppProgram] })
            : SettingsMerge.Merge(PolicyExcluding(TestAppProgram + ".exe"), null, null);
        var fileName = await CentreAsync(app, "FileName");
        var password = await CentreAsync(app, "Password");
        var remember = await CentreAsync(app, "Remember");
        var signIn = await CentreAsync(app, "SignIn");
        var watched = new WatchedDesktop(_desktop!);

        var (queue, _, steps) = await RecordAsync(app, async () =>
        {
            await TestDesktop.ClickAsync(fileName);
            await TestDesktop.TypeAsync("REPORT");
            await TestDesktop.ClickAsync(password);
            await TestDesktop.TypeAsync(Password);
            await TestDesktop.ClickAsync(remember);
            await TestDesktop.ControlAsync('S');
            await TestDesktop.ClickAsync(signIn);
        }, settings: settings, desktop: watched);

        using (queue)
        {
            var step = steps.Should().ContainSingle("however much is done in an excluded app, it is one step").Which;
            (step.Event.Type, step.Event.App.Name).Should().Be((EventTypes.ExcludedApp, "Nabu test app"));
            (step.Event.App.WindowTitle, step.Event.Control, step.Event.Viewport, step.ImageBytes).Should().Be(
                ((string?)null, (ControlInfo?)null, (SizeInfo?)null, (long?)null), "nothing but the app's name is kept");
            watched.Looks.Should().BeEmpty("nothing in an excluded app is captured or read with UI Automation");
            Directory.EnumerateFiles(_root, "*.png", SearchOption.AllDirectories).Should().BeEmpty();
            foreach (var file in Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories))
            {
                var json = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
                json.Should().NotContainEquivalentOf(Password).And.NotContainEquivalentOf("report").And.NotContain("File name");
            }
        }
    }

    /// <summary>
    /// WP-18, v1.0 acceptance 1: a recording of more than ten steps across the WPF test app, Notepad and Windows'
    /// Settings app. Each step is the right kind, in the right program, named for its control, with a screenshot of its
    /// size; the password is never written. Settings is a packaged app in a frame of ApplicationFrameHost's: its step
    /// names SystemSettings, not the frame's program (DSK-01, ADR 0085). Only switching to it is recorded, since its
    /// pages change between Windows builds; where this Windows has no Settings app, the test goes on without it and
    /// says so.
    /// </summary>
    [Fact]
    public async Task WP_18_eleven_steps_across_the_test_app_and_Notepad_are_named_for_their_controls_and_never_keep_the_password()
    {
        TestDesktop.RequireWindows();
        var ct = TestContext.Current.CancellationToken;
        using var app = await TestDesktop.StartAppAsync();
        using var notepad = await TestDesktop.StartNotepadAsync();
        using var settings = await TestDesktop.StartSettingsAsync();
        if (settings is null)
        {
            TestContext.Current.AddWarning("Windows' Settings app did not open here: the recording leaves it out.");
        }

        // Notepad beside the test app (over it where the monitor is too narrow); each is brought to the front before use.
        var frame = _desktop!.WindowAt(await CentreAsync(app, "SignIn"))!.Frame;
        var monitor = CaptureGeometry.MonitorAt(_desktop.Monitors(), frame.Center)!.Bounds;
        TestDesktop.Place(notepad.Window, new PixelRect(Math.Max(monitor.X, Math.Min(frame.Right + 8, monitor.Right - frame.Width)), frame.Y, frame.Width, frame.Height));
        await TestDesktop.BringToFrontAsync(app.Window);
        var fileName = await CentreAsync(app, "FileName");
        var password = await CentreAsync(app, "Password");
        var remember = await CentreAsync(app, "Remember");
        var signIn = await CentreAsync(app, "SignIn");
        var cancel = await CentreAsync(app, "Cancel");

        var (queue, recording, steps) = await RecordAsync(app, async () =>
        {
            await TestDesktop.ClickAsync(fileName);
            await TestDesktop.TypeAsync("REPORT");
            await TestDesktop.ClickAsync(password);
            await TestDesktop.TypeAsync(Password);
            await TestDesktop.ClickAsync(remember);
            await TestDesktop.ClickAsync(signIn);
            await TestDesktop.BringToFrontAsync(notepad.Window);
            var editor = await _desktop.FocusedElementAsync(ct);
            editor.Should().NotBeNull("Notepad's text has the keyboard");
            await TestDesktop.ClickAsync(editor!.Bounds.Center);
            await TestDesktop.TypeAsync("NOTES");
            if (settings is not null)
            {
                await TestDesktop.BringToFrontAsync(settings.Window);
            }

            await TestDesktop.BringToFrontAsync(app.Window);
            await TestDesktop.ClickAsync(cancel);
        });

        using (queue)
        {
            const string InTestApp = "NABU.RECORDER.TESTAPP";
            const string InNotepad = "NOTEPAD";
            var inSettings = TestDesktop.SettingsProcess.ToUpperInvariant();

            var notepadClick = steps.Where(s => s.Event.Type == EventTypes.Click && Program(s) == InNotepad).Select(s => s.Event.Control).Should().ContainSingle().Which!;
            notepadClick.ControlType.Should().BeOneOf(["Edit", "Document"], "Notepad's text box is an edit control or a document");
            notepadClick.Name.Should().NotBeNullOrWhiteSpace();

            // What was typed in Notepad is a step only where Notepad's text box gives UI Automation its text.
            var typedInNotepad = steps.Where(s => s.Event.Type == EventTypes.Input && Program(s) == InNotepad).ToList();
            typedInNotepad.Should().OnlyContain(s => s.Event.Value!.Contains("notes", StringComparison.OrdinalIgnoreCase));
            List<(string, string, string?)> expected =
            [
                (EventTypes.Click, InTestApp, "File name:"),
                (EventTypes.Input, InTestApp, "File name:"),
                (EventTypes.Click, InTestApp, "Password"),
                (EventTypes.Input, InTestApp, "Password"),
                (EventTypes.Click, InTestApp, "Remember me"),
                (EventTypes.Check, InTestApp, "Remember me"),
                (EventTypes.Click, InTestApp, "Sign in"),
                (EventTypes.SwitchWindow, InNotepad, null),
                (EventTypes.Click, InNotepad, notepadClick.Name),
            ];
            if (settings is not null)
            {
                expected.Add((EventTypes.SwitchWindow, inSettings, null));
            }

            expected.AddRange([(EventTypes.SwitchWindow, InTestApp, null), (EventTypes.Click, InTestApp, "Cancel")]);
            steps.Except(typedInNotepad).Select(s => (s.Event.Type, Program(s), s.Event.Control?.Name)).Should().Equal(expected);
            steps.Select(Program).Should().NotContain("APPLICATIONFRAMEHOST", "a packaged app's steps name the app, not the frame around it");
            steps.Count.Should().BeGreaterThanOrEqualTo(11);
            steps.Single(s => s.Event.Type == EventTypes.Input && s.Event.Control!.Name == "File name:").Event.Value.Should().Be("report");
            steps.Single(s => s.Event.Type == EventTypes.Input && s.Event.Control!.Name == "Password").Event.Should().Match<DesktopEvent>(e => e.Masked && e.Value == null);

            foreach (var file in Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories))
            {
                (await File.ReadAllTextAsync(file, ct)).Should().NotContainEquivalentOf(Password, "the password is never written to disk");
            }

            foreach (var step in steps.Where(s => s.Event.Viewport is not null))
            {
                var image = await queue.ImageAsync(recording.ClientId, step.Id, ct);
                PngSize(image!).Should().Be((step.Event.Viewport!.Width, step.Event.Viewport.Height), $"step {step.Event.Order} is the size of its screenshot");
            }
        }

        static string Program(QueuedStep step) => step.Event.App.ProcessName.ToUpperInvariant();
    }

    private async Task AssertClicksLandAsync(TestApp app, CaptureMode mode)
    {
        var targets = new[] { "SignIn", "Remember", "Country" };
        var expected = new List<(string Id, ElementSnapshot Element)>();
        var (queue, _, steps) = await RecordAsync(app, async () =>
        {
            foreach (var id in targets)
            {
                var element = (await _desktop!.FindAsync(app.Window, id, TestContext.Current.CancellationToken))!;
                expected.Add((id, element));
                await TestDesktop.ClickAsync(element.Bounds.Center);
            }
        }, mode);

        using (queue)
        {
            foreach (var (id, element) in expected)
            {
                var step = steps.First(s => s.Event.Control?.AutomationId == id);
                var area = mode == CaptureMode.Window
                    ? CaptureGeometry.ForWindow(_desktop!.Monitors(), _desktop.WindowAt(element.Bounds.Center)!.Frame)!
                    : CaptureGeometry.ForMonitor(_desktop!.Monitors(), element.Bounds.Center)!;
                var point = area.ToImage(element.Bounds.Center)!.Value;
                var box = area.ToImage(element.Bounds)!.Value;

                step.Event.Point!.X.Should().BeCloseTo(point.X, Tolerance, $"{id} in {mode} mode");
                step.Event.Point.Y.Should().BeCloseTo(point.Y, Tolerance, $"{id} in {mode} mode");
                step.Event.Control!.BoundingBox!.X.Should().BeCloseTo(box.X, Tolerance);
                step.Event.Control.BoundingBox.Y.Should().BeCloseTo(box.Y, Tolerance);
                step.Event.Control.BoundingBox.Width.Should().BeCloseTo(box.Width, Tolerance);
                step.Event.Control.BoundingBox.Height.Should().BeCloseTo(box.Height, Tolerance);
                step.Event.Capture!.Scale.Should().BeApproximately(area.Scale, 0.01);
            }
        }
    }

    private async Task<(OfflineQueue Queue, QueuedRecording Recording, IReadOnlyList<QueuedStep> Steps)> RecordAsync(
        TestApp app, Func<Task> act, CaptureMode mode = CaptureMode.Window, RecorderSettings? settings = null, IDesktop? desktop = null)
    {
        var queue = new OfflineQueue(_root);
        var recording = await queue.CreateAsync(new Uri("https://nabu.example.com/"), null, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        settings ??= SettingsMerge.Merge(null, null, new SettingValues { CaptureMode = mode });
        await using (var session = new RecorderSession(desktop ?? _desktop!, queue, recording, settings, RedactionPolicy.None, TimeProvider.System, NullLogger.Instance)
        {
            DoubleClickTime = WindowsDesktop.DoubleClickTime(),
            DoubleClickDistance = WindowsDesktop.DoubleClickDistance(),
        })
        {
            using var hooks = new InputHooks();
            session.Start();
            hooks.Record(session.Post);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await act();
            await Task.Delay(1000, TestContext.Current.CancellationToken);
            hooks.Record(null);
            await session.StopAsync(TestContext.Current.CancellationToken);
        }

        app.Window.Should().NotBe(0);
        return (queue, recording, await queue.StepsAsync(recording.ClientId, TestContext.Current.CancellationToken));
    }

    private async Task<PixelPoint> CentreAsync(TestApp app, string automationId)
    {
        var element = await _desktop!.FindAsync(app.Window, automationId, TestContext.Current.CancellationToken);
        element.Should().NotBeNull($"the test app has {automationId}");
        return element!.Bounds.Center;
    }

    private static (int Width, int Height) PngSize(byte[] png) =>
        (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));

    /// <summary>DSK-03: runs the region picker as the app does, on a WPF thread, does <paramref name="act"/> once it shows, and returns its answer.</summary>
    private static async Task<CaptureArea?> PickAsync(PixelRect? last, Func<Task> act)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var picking = TestDesktop.OnUiThreadAsync(() => RegionPicker.PickAsync(last, timeout.Token));
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        await act();
        var region = await picking;
        timeout.IsCancellationRequested.Should().BeFalse("the picker answered before the time ran out");
        return region;
    }

    /// <summary>
    /// DSK-07, DSK-11: the policy an administrator sets with Group Policy, read by the recorder's own code from a key of
    /// the current user's that stands in for the computer's (writing HKEY_LOCAL_MACHINE would need an administrator).
    /// </summary>
    private static SettingValues PolicyExcluding(string program)
    {
        var name = @"Software\NabuUiTests-" + Guid.NewGuid().ToString("N");
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(name);
            using (var list = root.CreateSubKey(RegistryPolicy.KeyPath + @"\" + RegistryPolicy.ExcludedAppsKey))
            {
                list.SetValue("1", program);
            }

            var policy = RegistryPolicy.Read(root);
            policy.Should().NotBeNull();
            policy!.ExcludedApps.Should().Equal(program);
            return policy;
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
        }
    }

    /// <summary>The mean brightness of a frame (every fourth pixel each way), 0 to 765.</summary>
    private static double Brightness(CapturedFrame frame)
    {
        long sum = 0;
        long count = 0;
        for (var y = 0; y < frame.Height; y += 4)
        {
            for (var x = 0; x < frame.Width; x += 4)
            {
                var i = (y * frame.RowPitch) + (x * 4);
                sum += frame.Pixels[i] + frame.Pixels[i + 1] + frame.Pixels[i + 2];
                count++;
            }
        }

        return count == 0 ? 0 : (double)sum / count;
    }
}
