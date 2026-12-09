using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Queue;
using Nabu.Recorder.Core.Upload;

namespace Nabu.Recorder.Core.Tests;

/// <summary>DSK-06: recordings wait on disk across restarts, and uploads are retried on a schedule that backs off.</summary>
public sealed class QueueAndRetryTests : IDisposable
{
    private static readonly Uri Server = new("https://nabu.example.com/");
    private readonly string _root = Directory.CreateTempSubdirectory("nabu-queue-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Recordings_and_their_steps_survive_the_recorder_restarting()
    {
        Guid recordingId;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        using (var queue = new OfflineQueue(_root))
        {
            var recording = await queue.CreateAsync(Server, null, DateTimeOffset.UtcNow, Ct);
            recordingId = recording.ClientId;
            await queue.AddStepAsync(recordingId, Step(second, 20), [1, 2, 3], Ct);
            await queue.AddStepAsync(recordingId, Step(first, 10), null, Ct);
            await queue.UpdateAsync(recording with { ServerId = Guid.NewGuid() }, Ct);
        }

        using var restarted = new OfflineQueue(_root);
        var recordings = await restarted.ListAsync(Ct);
        recordings.Should().ContainSingle().Which.ServerId.Should().NotBeNull();
        var steps = await restarted.StepsAsync(recordingId, Ct);
        steps.Select(s => (s.Id, s.ImageBytes)).Should().Equal((first, null), (second, 3L));
        (await restarted.ImageAsync(recordingId, second, Ct)).Should().Equal(1, 2, 3);
        Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_saved_again_replaces_the_first_and_a_deleted_or_removed_one_is_gone()
    {
        using var queue = new OfflineQueue(_root);
        var recording = await queue.CreateAsync(Server, null, DateTimeOffset.UtcNow, Ct);
        var id = Guid.NewGuid();

        await queue.AddStepAsync(recording.ClientId, Step(id, 1), [9, 9], Ct);
        await queue.UpdateStepAsync(recording.ClientId, (await queue.StepsAsync(recording.ClientId, Ct))[0] with { Uploaded = true }, Ct);
        await queue.AddStepAsync(recording.ClientId, Step(id, 1) with { Event = Step(id, 1).Event with { Type = EventTypes.DoubleClick } }, [9, 9], Ct);

        var step = (await queue.StepsAsync(recording.ClientId, Ct)).Should().ContainSingle().Subject;
        (step.Event.Type, step.Uploaded).Should().Be((EventTypes.DoubleClick, false), "a changed step is uploaded again");

        await queue.DeleteStepAsync(recording.ClientId, id, Ct);
        (await queue.StepsAsync(recording.ClientId, Ct)).Should().BeEmpty();
        await queue.RemoveAsync(recording.ClientId, Ct);
        (await queue.ListAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_damaged_file_is_skipped_rather_than_stopping_every_upload()
    {
        using var queue = new OfflineQueue(_root);
        var good = await queue.CreateAsync(Server, null, DateTimeOffset.UtcNow, Ct);
        var damaged = Path.Combine(_root, "recordings", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(damaged);
        await File.WriteAllTextAsync(Path.Combine(damaged, "recording.json"), "{ not json", Ct);

        (await queue.ListAsync(Ct)).Should().ContainSingle().Which.ClientId.Should().Be(good.ClientId);
    }

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(7, 1920)]
    [InlineData(8, 3600)]
    [InlineData(40, 3600)]
    public void Waits_start_at_30_seconds_and_double_up_to_an_hour(int failures, int seconds)
    {
        new RetrySchedule(() => 0.5).Delay(failures).Should().Be(TimeSpan.FromSeconds(seconds));
    }

    [Fact]
    public void Each_wait_is_up_to_20_percent_shorter_or_longer()
    {
        new RetrySchedule(() => 0).Delay(1).Should().Be(TimeSpan.FromSeconds(24));
        new RetrySchedule(() => 1).Delay(1).Should().Be(TimeSpan.FromSeconds(36));
        new RetrySchedule(() => 1).Delay(9).Should().Be(TimeSpan.FromSeconds(4320));
    }

    [Fact]
    public void A_server_that_says_when_to_come_back_is_waited_for_up_to_an_hour()
    {
        var schedule = new RetrySchedule(() => 0.5);

        schedule.Delay(1, TimeSpan.FromMinutes(5)).Should().Be(TimeSpan.FromMinutes(5));
        schedule.Delay(1, TimeSpan.FromHours(3)).Should().Be(TimeSpan.FromHours(1));
        schedule.Delay(1, TimeSpan.Zero).Should().Be(TimeSpan.FromSeconds(30));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    internal static QueuedStep Step(Guid id, int order) => new()
    {
        Id = id,
        Event = new DesktopEvent { Order = order, Type = EventTypes.Click, App = new AppInfo { ProcessName = "notepad", Name = "Notepad" } },
    };
}
