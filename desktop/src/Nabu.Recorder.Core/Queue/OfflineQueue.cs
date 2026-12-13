using System.Text.Json;
using Nabu.Recorder.Core.Model;

namespace Nabu.Recorder.Core.Queue;

/// <summary>A recording kept on the computer until the server has made it a guide (DSK-06).</summary>
public sealed record QueuedRecording
{
    /// <summary>The recorder's own id for the recording, sent as <c>clientId</c> so starting it again is idempotent.</summary>
    public required Guid ClientId { get; init; }

    public required Uri ServerUrl { get; init; }

    /// <summary>The workspace to record into; null for the person's current one.</summary>
    public Guid? WorkspaceId { get; init; }

    public DateTimeOffset StartedUtc { get; init; }

    /// <summary>When the person stopped recording; until then the recording takes steps and is not completed.</summary>
    public DateTimeOffset? StoppedUtc { get; init; }

    /// <summary>The server's id once the recording was started there.</summary>
    public Guid? ServerId { get; init; }

    /// <summary>When the server accepted the list of steps; the guide is being made.</summary>
    public DateTimeOffset? CompletedUtc { get; init; }

    /// <summary>The guide in the web editor, once it is made.</summary>
    public Uri? EditorUrl { get; init; }

    /// <summary>Why the server refused the recording for good; it stays on the computer until the person discards it.</summary>
    public string? Failure { get; init; }

    public bool IsStopped => StoppedUtc is not null;
}

/// <summary>A step kept on the computer: its id (the upload's idempotency key), its event, and how far its upload got.</summary>
public sealed record QueuedStep
{
    public required Guid Id { get; init; }

    public required DesktopEvent Event { get; init; }

    /// <summary>The size of its (already blurred) screenshot; null when it has none.</summary>
    public long? ImageBytes { get; init; }

    /// <summary>The server has the event and the whole screenshot.</summary>
    public bool Uploaded { get; init; }

    /// <summary>The server refused the step (400); it is left out of the guide.</summary>
    public string? Rejected { get; init; }

    public int Order => Event.Order;
}

/// <summary>
/// DSK-06 (ADR 0068): recordings wait on disk, under <c>%LOCALAPPDATA%\Nabu\Recorder</c>, until the server has them,
/// however long the network is down, and survive the recorder and the computer restarting. Each recording is a folder
/// with <c>recording.json</c> and, in <c>steps</c>, a JSON file and a PNG for each step. Every file is written to a
/// temporary name first and then renamed, so a crash leaves the old file or the new one, never half of one. Screenshots
/// are kept only after they were blurred. The folder is in the person's profile, which only they can read.
/// </summary>
public sealed class OfflineQueue : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(DesktopEvent.JsonOptions) { WriteIndented = false };

    private readonly string _root;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public OfflineQueue(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.Combine(root, "recordings");
        Directory.CreateDirectory(_root);
    }

    /// <summary>The recorder's folder in the person's profile: <c>%LOCALAPPDATA%\Nabu\Recorder</c>.</summary>
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nabu", "Recorder");

    public async Task<QueuedRecording> CreateAsync(Uri serverUrl, Guid? workspaceId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var recording = new QueuedRecording { ClientId = Guid.CreateVersion7(now), ServerUrl = serverUrl, WorkspaceId = workspaceId, StartedUtc = now };
        await LockedAsync(() => WriteAsync(RecordingFile(recording.ClientId), recording, cancellationToken), cancellationToken);
        return recording;
    }

    public async Task<IReadOnlyList<QueuedRecording>> ListAsync(CancellationToken cancellationToken = default) =>
        await LockedAsync(
            async () =>
            {
                var recordings = new List<QueuedRecording>();
                foreach (var folder in Directory.EnumerateDirectories(_root))
                {
                    if (Guid.TryParseExact(Path.GetFileName(folder), "N", out var id) && await ReadAsync<QueuedRecording>(RecordingFile(id), cancellationToken) is { } recording)
                    {
                        recordings.Add(recording);
                    }
                }

                return (IReadOnlyList<QueuedRecording>)[.. recordings.OrderBy(r => r.StartedUtc)];
            },
            cancellationToken);

    public Task<QueuedRecording?> GetAsync(Guid recordingId, CancellationToken cancellationToken = default) =>
        LockedAsync(() => ReadAsync<QueuedRecording>(RecordingFile(recordingId), cancellationToken), cancellationToken);

    /// <summary>Saves what changed about a recording (its server id, that it stopped or completed).</summary>
    public Task UpdateAsync(QueuedRecording recording, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        return LockedAsync(
            async () =>
            {
                if (!Directory.Exists(Folder(recording.ClientId)))
                {
                    throw new InvalidOperationException("The recording is no longer on this computer.");
                }

                await WriteAsync(RecordingFile(recording.ClientId), recording, cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>Keeps a step and its screenshot (already blurred). Saving a step again replaces it.</summary>
    public Task AddStepAsync(Guid recordingId, QueuedStep step, byte[]? png, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);
        return LockedAsync(
            async () =>
            {
                Directory.CreateDirectory(StepsFolder(recordingId));
                var image = ImageFile(recordingId, step.Id);
                if (png is not null)
                {
                    await WriteBytesAsync(image, png, cancellationToken);
                }
                else
                {
                    File.Delete(image);
                }

                await WriteAsync(StepFile(recordingId, step.Id), step with { ImageBytes = png?.LongLength, Uploaded = false, Rejected = null }, cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>Saves how far a step's upload got.</summary>
    public Task UpdateStepAsync(Guid recordingId, QueuedStep step, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);
        return LockedAsync(
            async () =>
            {
                if (File.Exists(StepFile(recordingId, step.Id)))
                {
                    await WriteAsync(StepFile(recordingId, step.Id), step, cancellationToken);
                }
            },
            cancellationToken);
    }

    /// <summary>Removes a step the person deleted in the preview before it was uploaded.</summary>
    public Task DeleteStepAsync(Guid recordingId, Guid stepId, CancellationToken cancellationToken = default) =>
        LockedAsync(
            () =>
            {
                File.Delete(StepFile(recordingId, stepId));
                File.Delete(ImageFile(recordingId, stepId));
                return Task.CompletedTask;
            },
            cancellationToken);

    /// <summary>The recording's steps in their order.</summary>
    public Task<IReadOnlyList<QueuedStep>> StepsAsync(Guid recordingId, CancellationToken cancellationToken = default) =>
        LockedAsync(
            async () =>
            {
                var folder = StepsFolder(recordingId);
                var steps = new List<QueuedStep>();
                if (Directory.Exists(folder))
                {
                    foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
                    {
                        if (await ReadAsync<QueuedStep>(file, cancellationToken) is { } step)
                        {
                            steps.Add(step);
                        }
                    }
                }

                return (IReadOnlyList<QueuedStep>)[.. steps.OrderBy(s => s.Order).ThenBy(s => s.Id)];
            },
            cancellationToken);

    public async Task<byte[]?> ImageAsync(Guid recordingId, Guid stepId, CancellationToken cancellationToken = default)
    {
        var file = ImageFile(recordingId, stepId);
        return File.Exists(file) ? await File.ReadAllBytesAsync(file, cancellationToken) : null;
    }

    /// <summary>Deletes a recording and its screenshots: once its guide is made, or when the person discards it.</summary>
    public Task RemoveAsync(Guid recordingId, CancellationToken cancellationToken = default) =>
        LockedAsync(
            () =>
            {
                var folder = Folder(recordingId);
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }

                return Task.CompletedTask;
            },
            cancellationToken);

    public void Dispose() => _lock.Dispose();

    private string Folder(Guid recordingId) => Path.Combine(_root, recordingId.ToString("N"));

    private string RecordingFile(Guid recordingId) => Path.Combine(Folder(recordingId), "recording.json");

    private string StepsFolder(Guid recordingId) => Path.Combine(Folder(recordingId), "steps");

    private string StepFile(Guid recordingId, Guid stepId) => Path.Combine(StepsFolder(recordingId), stepId.ToString("N") + ".json");

    private string ImageFile(Guid recordingId, Guid stepId) => Path.Combine(StepsFolder(recordingId), stepId.ToString("N") + ".png");

    private async Task LockedAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            await action();
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<T> LockedAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _lock.Release();
        }
    }

    private static async Task WriteAsync<T>(string path, T value, CancellationToken cancellationToken) =>
        await WriteBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(value, Json), cancellationToken);

    private static async Task WriteBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
        File.Move(temporary, path, overwrite: true);
    }

    private static async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<T>(stream, Json, cancellationToken);
        }
        catch (JsonException)
        {
            // A file damaged outside the recorder is skipped rather than stopping every other upload.
            return null;
        }
    }
}
