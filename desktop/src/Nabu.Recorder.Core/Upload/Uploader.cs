using Microsoft.Extensions.Logging;
using Nabu.Recorder.Core.Queue;

namespace Nabu.Recorder.Core.Upload;

/// <summary>What one pass of the uploader did.</summary>
public enum UploadPass
{
    /// <summary>Nothing is waiting.</summary>
    Idle,

    /// <summary>Everything that could be sent was sent; recordings still being recorded or made into guides wait.</summary>
    Progress,

    /// <summary>The server could not be reached or asked to wait: try again after <see cref="Uploader.NextDelay"/>.</summary>
    RetryLater,

    /// <summary>The server refused the token: the person must sign in again.</summary>
    SignInNeeded,
}

/// <summary>A guide the server made from a recording, ready to open in the web editor.</summary>
public sealed record GuideReady(Guid RecordingClientId, Uri EditorUrl);

/// <summary>
/// DSK-06 (ADR 0068): sends what waits in the <see cref="OfflineQueue"/> to the server, oldest recording first. Every call
/// can be repeated: the recording is started with its client id, each step is put by its id, screenshots larger than
/// <see cref="RecordingApiClient.ChunkSize"/> go up in chunks that resume where the server's copy ends, and the recording is
/// completed with the ids of its steps. A step the server refuses (400) is left out of the guide; a recording the server
/// refuses for good is kept, with the reason, until the person discards it. When the network or the server fails, the
/// pass stops and <see cref="NextDelay"/> says when to try again (<see cref="RetrySchedule"/>).
/// </summary>
public sealed partial class Uploader(
    OfflineQueue queue,
    Func<Uri, RecordingApiClient> clients,
    TimeProvider time,
    ILogger<Uploader> logger,
    RetrySchedule? schedule = null)
{
    private readonly RetrySchedule _schedule = schedule ?? new RetrySchedule();
    private int _failures;

    /// <summary>When to run the next pass after <see cref="UploadPass.RetryLater"/>.</summary>
    public TimeSpan NextDelay { get; private set; } = RetrySchedule.First;

    /// <summary>Raised when a recording's guide is ready; the app opens it in the browser.</summary>
    public event EventHandler<GuideReady>? GuideReady;

    /// <summary>Sends everything that can be sent now.</summary>
    public async Task<UploadPass> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var recordings = await queue.ListAsync(cancellationToken);
        var pending = recordings.Where(r => r.Failure is null).ToList();
        if (pending.Count == 0)
        {
            _failures = 0;
            return UploadPass.Idle;
        }

        try
        {
            foreach (var recording in pending)
            {
                await UploadAsync(recording, clients(recording.ServerUrl), cancellationToken);
            }

            _failures = 0;
            return UploadPass.Progress;
        }
        catch (RecordingApiException e) when (e.NeedsSignIn)
        {
            LogSignIn(logger);
            return UploadPass.SignInNeeded;
        }
        catch (RecordingApiException e) when (e.IsTransient)
        {
            _failures++;
            NextDelay = _schedule.Delay(_failures, e.RetryAfter);
            LogRetry(logger, e.StatusCode is { } status ? (int)status : 0, NextDelay);
            return UploadPass.RetryLater;
        }
    }

    private async Task UploadAsync(QueuedRecording recording, RecordingApiClient api, CancellationToken cancellationToken)
    {
        try
        {
            if (recording.ServerId is null)
            {
                var started = await api.StartAsync(recording.ClientId, recording.WorkspaceId, cancellationToken);
                recording = recording with { ServerId = started.Id };
                await queue.UpdateAsync(recording, cancellationToken);
            }

            var serverId = recording.ServerId.Value;
            if (recording.CompletedUtc is null)
            {
                var steps = await queue.StepsAsync(recording.ClientId, cancellationToken);
                foreach (var step in steps.Where(s => !s.Uploaded && s.Rejected is null))
                {
                    await UploadStepAsync(recording, serverId, step, api, cancellationToken);
                }

                if (!recording.IsStopped)
                {
                    return;
                }

                var kept = (await queue.StepsAsync(recording.ClientId, cancellationToken)).Where(s => s.Uploaded).Select(s => s.Id).ToList();
                if (kept.Count == 0)
                {
                    await FailAsync(recording, "The recording has no steps the server took.", cancellationToken);
                    return;
                }

                await api.CompleteAsync(serverId, kept, cancellationToken);
                recording = recording with { CompletedUtc = time.GetUtcNow() };
                await queue.UpdateAsync(recording, cancellationToken);
            }

            // The guide is made by a job on the server; until then, the next pass asks again.
            var state = await api.GetAsync(serverId, cancellationToken);
            if (state.IsComplete && state.EditorUrl is { } editor)
            {
                await queue.RemoveAsync(recording.ClientId, cancellationToken);
                GuideReady?.Invoke(this, new GuideReady(recording.ClientId, editor));
            }
            else if (state.IsFailed)
            {
                await FailAsync(recording, state.FailureReason ?? "The server could not make a guide of the recording.", cancellationToken);
            }
        }
        catch (RecordingApiException e) when (!e.IsTransient && !e.NeedsSignIn)
        {
            // 403 (no longer allowed to record there), 404 (deleted), 409 (closed), 400 (refused).
            await FailAsync(recording, e.Message, cancellationToken);
        }
    }

    private async Task UploadStepAsync(QueuedRecording recording, Guid serverId, QueuedStep step, RecordingApiClient api, CancellationToken cancellationToken)
    {
        var png = step.ImageBytes is not null ? await queue.ImageAsync(recording.ClientId, step.Id, cancellationToken) : null;
        try
        {
            var state = await api.PutStepAsync(serverId, step.Id, step.Event, png, cancellationToken);
            if (png is { Length: > RecordingApiClient.ChunkSize } && !state.HasImage)
            {
                await api.SendImageAsync(serverId, step.Id, png, state.ReceivedBytes ?? 0, cancellationToken);
            }

            await queue.UpdateStepAsync(recording.ClientId, step with { Uploaded = true }, cancellationToken);
        }
        catch (RecordingApiException e) when (e.StatusCode == System.Net.HttpStatusCode.BadRequest)
        {
            LogRejected(logger, step.Order, e.Message);
            await queue.UpdateStepAsync(recording.ClientId, step with { Rejected = e.Message }, cancellationToken);
        }
    }

    private async Task FailAsync(QueuedRecording recording, string reason, CancellationToken cancellationToken)
    {
        LogFailed(logger, reason);
        await queue.UpdateAsync(recording with { Failure = reason }, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server refused the token; the recorder must sign in again.")]
    private static partial void LogSignIn(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Upload failed (HTTP {Status}, 0 when unreachable); trying again in {Delay}.")]
    private static partial void LogRetry(ILogger logger, int status, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server refused step {Order}: {Reason}")]
    private static partial void LogRejected(ILogger logger, int order, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server refused a recording: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason);
}
