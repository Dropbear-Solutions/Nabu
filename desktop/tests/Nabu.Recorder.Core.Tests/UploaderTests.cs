using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Queue;
using Nabu.Recorder.Core.Upload;

namespace Nabu.Recorder.Core.Tests;

/// <summary>
/// DSK-06 (ADR 0045, ADR 0068): what waits on disk reaches the server through recording API v1.1: idempotent starts and
/// steps, large screenshots in chunks that resume, retries that back off and honour Retry-After, a step the server
/// refuses left out, and the guide opened in the editor at the end.
/// </summary>
public sealed class UploaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nabu-upload-").FullName;
    private readonly FakeServer _server = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero));
    private readonly OfflineQueue _queue;
    private readonly Uploader _uploader;

    public UploaderTests()
    {
        _queue = new OfflineQueue(_root);
        _uploader = new Uploader(_queue, _ => new RecordingApiClient(_server.Client()), _time, NullLogger<Uploader>.Instance, new RetrySchedule(() => 0.5));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_finished_recording_is_uploaded_completed_and_its_guide_opened_then_removed_from_the_computer()
    {
        var recording = await RecordingAsync(stopped: true);
        var steps = new[] { QueueAndRetryTests.Step(Guid.NewGuid(), 1), QueueAndRetryTests.Step(Guid.NewGuid(), 2) };
        await _queue.AddStepAsync(recording.ClientId, steps[0], [1, 2, 3], Ct);
        await _queue.AddStepAsync(recording.ClientId, steps[1], null, Ct);
        GuideReady? ready = null;
        _uploader.GuideReady += (_, e) => ready = e;

        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.Progress);

        _server.Steps.Keys.Should().BeEquivalentTo(steps.Select(s => s.Id));
        _server.Steps[steps[0].Id].Image.Should().Equal(1, 2, 3);
        _server.CompletedStepIds.Should().BeEquivalentTo(steps.Select(s => s.Id));
        ready!.EditorUrl.AbsolutePath.Should().EndWith("/edit");
        (await _queue.ListAsync(Ct)).Should().BeEmpty("the recording is on the server now");
        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.Idle);
    }

    [Fact]
    public async Task Steps_go_up_while_recording_and_the_recording_is_completed_only_once_stopped()
    {
        var recording = await RecordingAsync(stopped: false);
        await _queue.AddStepAsync(recording.ClientId, QueueAndRetryTests.Step(Guid.NewGuid(), 1), null, Ct);

        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.Progress);
        _server.Steps.Should().ContainSingle();
        _server.CompletedStepIds.Should().BeNull();

        await _queue.AddStepAsync(recording.ClientId, QueueAndRetryTests.Step(Guid.NewGuid(), 2), null, Ct);
        await _queue.UpdateAsync((await _queue.GetAsync(recording.ClientId, Ct))! with { StoppedUtc = _time.GetUtcNow() }, Ct);
        await _uploader.RunOnceAsync(Ct);

        _server.Calls.Count(c => c is ("POST", "/api/v1/recordings")).Should().Be(1, "the server's id was kept");
        _server.CompletedStepIds.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_large_screenshot_goes_up_in_chunks_and_resumes_where_the_servers_copy_ends()
    {
        var recording = await RecordingAsync(stopped: true);
        var step = QueueAndRetryTests.Step(Guid.NewGuid(), 1);
        var png = new byte[(RecordingApiClient.ChunkSize * 2) + 1234];
        Random.Shared.NextBytes(png);
        await _queue.AddStepAsync(recording.ClientId, step, png, Ct);

        // The network fails on the second chunk.
        _server.Intercept = (request, _) => request.Content?.Headers.ContentRange?.From == RecordingApiClient.ChunkSize
            ? throw new HttpRequestException("connection reset")
            : (HttpResponseMessage?)null;
        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.RetryLater);
        _server.Steps[step.Id].Image.Should().HaveCount(RecordingApiClient.ChunkSize);

        // The next pass continues from the server's copy; one that is told nothing arrived is put right by the server (409).
        _server.Intercept = null;
        _server.ReportNothingReceived = true;
        var calls = _server.Calls.Count;
        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.Progress);

        _server.Steps[step.Id].Image.Should().Equal(png);
        _server.Calls.Skip(calls).Count(c => c.Path.EndsWith("/image", StringComparison.Ordinal)).Should().Be(3, "one refused chunk, then the two the server lacked");
        _server.CompletedStepIds.Should().Equal(step.Id);
    }

    [Fact]
    public async Task When_the_server_is_down_the_pass_stops_and_waits_longer_each_time_or_as_long_as_it_asks()
    {
        await RecordingAsync(stopped: true);

        _server.Failures.Enqueue(() => FakeServer.Unavailable());
        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.RetryLater);
        _uploader.NextDelay.Should().Be(TimeSpan.FromSeconds(30));

        _server.Failures.Enqueue(() => throw new HttpRequestException("no route"));
        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.RetryLater);
        _uploader.NextDelay.Should().Be(TimeSpan.FromSeconds(60));

        _server.Failures.Enqueue(() => FakeServer.Unavailable(TimeSpan.FromMinutes(7)));
        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.RetryLater);
        _uploader.NextDelay.Should().Be(TimeSpan.FromMinutes(7));

        _server.Failures.Enqueue(() => FakeServer.Status(HttpStatusCode.TooManyRequests));
        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.RetryLater);
        _uploader.NextDelay.Should().Be(TimeSpan.FromSeconds(240));
    }

    [Fact]
    public async Task A_refused_token_asks_the_person_to_sign_in_and_keeps_everything()
    {
        await RecordingAsync(stopped: true);
        _server.Failures.Enqueue(() => FakeServer.Status(HttpStatusCode.Unauthorized));

        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.SignInNeeded);

        (await _queue.ListAsync(Ct)).Should().ContainSingle().Which.Failure.Should().BeNull();
    }

    [Fact]
    public async Task A_step_the_server_refuses_is_left_out_and_a_recording_it_refuses_is_kept_with_the_reason()
    {
        var recording = await RecordingAsync(stopped: true);
        var good = QueueAndRetryTests.Step(Guid.NewGuid(), 1);
        var refused = QueueAndRetryTests.Step(Guid.NewGuid(), 2) with { Event = good.Event with { Order = 2, App = new AppInfo { ProcessName = "refused" } } };
        await _queue.AddStepAsync(recording.ClientId, good, null, Ct);
        await _queue.AddStepAsync(recording.ClientId, refused, null, Ct);

        await _uploader.RunOnceAsync(Ct);

        _server.CompletedStepIds.Should().Equal(good.Id);

        var other = await RecordingAsync(stopped: true);
        _server.Failures.Enqueue(() => FakeServer.Status(HttpStatusCode.Forbidden));
        await _uploader.RunOnceAsync(Ct);
        (await _queue.GetAsync(other.ClientId, Ct))!.Failure.Should().NotBeNullOrEmpty();
        (await _uploader.RunOnceAsync(Ct)).Should().Be(UploadPass.Idle, "a refused recording waits for the person");
    }

    [Fact]
    public async Task The_access_token_is_refreshed_once_when_the_server_refuses_it()
    {
        var tokens = new Tokens();
        using var client = new HttpClient(new BearerTokenHandler(tokens, FakeServer.Address) { InnerHandler = _server }) { BaseAddress = FakeServer.Address };
        _server.Failures.Enqueue(() => FakeServer.Status(HttpStatusCode.Unauthorized));

        var started = await new RecordingApiClient(client).StartAsync(Guid.NewGuid(), null, Ct);

        started.Id.Should().NotBeEmpty();
        tokens.Refreshes.Should().Be(1);
        _server.LastAuthorization.Should().Be("Bearer token-1");
    }

    public void Dispose()
    {
        _queue.Dispose();
        _server.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private async Task<QueuedRecording> RecordingAsync(bool stopped)
    {
        var recording = await _queue.CreateAsync(FakeServer.Address, null, _time.GetUtcNow(), Ct);
        if (stopped)
        {
            recording = recording with { StoppedUtc = _time.GetUtcNow() };
            await _queue.UpdateAsync(recording, Ct);
        }

        return recording;
    }

    private sealed class Tokens : IAccessTokenSource
    {
        public int Refreshes { get; private set; }

        public Task<string?> GetAccessTokenAsync(Uri server, bool forceRefresh, CancellationToken cancellationToken)
        {
            if (forceRefresh)
            {
                Refreshes++;
            }

            return Task.FromResult<string?>($"token-{Refreshes}");
        }
    }
}
