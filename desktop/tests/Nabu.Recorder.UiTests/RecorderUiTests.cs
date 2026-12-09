using System.Buffers.Binary;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Privacy;
using Nabu.Recorder.Core.Queue;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Core.Settings;
using Nabu.Recorder.Windows.Desktop;
using Nabu.Recorder.Windows.Input;

namespace Nabu.Recorder.UiTests;

/// <summary>
/// DSK-01 to DSK-04, CAP-13 (ADR 0068): the recorder with the real hooks, UI Automation and capture, against the WPF
/// test app. A click must land within four physical pixels of the control's centre in the screenshot, at whatever
/// scale the monitor has; run the suite at 100 %, 150 % and 200 % to cover each.
/// </summary>
[Trait("Category", "Desktop")]
public sealed class RecorderUiTests : IAsyncLifetime
{
    private const int Tolerance = 4;
    private const string Password = "SECRET9";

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
        Assert.SkipUnless(Math.Abs(window.Scale - scale) < 0.01, $"The test app's monitor is at {window.Scale:P0}; this case needs {scale:P0}.");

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
        TestApp app, Func<Task> act, CaptureMode mode = CaptureMode.Window)
    {
        var queue = new OfflineQueue(_root);
        var recording = await queue.CreateAsync(new Uri("https://nabu.example.com/"), null, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        var settings = SettingsMerge.Merge(null, null, new SettingValues { CaptureMode = mode });
        await using (var session = new RecorderSession(_desktop!, queue, recording, settings, RedactionPolicy.None, TimeProvider.System, NullLogger.Instance)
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
}
