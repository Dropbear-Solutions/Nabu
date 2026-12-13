using System.Text.Json;
using Nabu.Core.Privacy;
using Nabu.Recorder.Core.Upload;

namespace Nabu.Recorder.Core.Privacy;

/// <summary>
/// PRV-04, PRV-05 (ADR 0047, ADR 0068): the workspace's recording policy as the recorder applies it. The policy is read
/// when a recording starts and kept on disk, so a recording started without a network follows the policy last seen. A
/// recording into a workspace whose policy was never read is in strict mode with the server's default detectors: the
/// workspace may require it. Strict mode from the organisation or the person is added; it is never taken away.
/// </summary>
public sealed class PolicyCache(string root)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The policy to record with, from the server's answer, or else what was last seen, or else strict mode.</summary>
    public async Task<(RedactionPolicy Policy, bool FromServer)> ResolveAsync(
        Uri server, Guid? workspaceId, Func<CancellationToken, Task<RecordingPolicyDto>> fetch, bool strictFromSettings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(fetch);
        var file = File(server, workspaceId);
        RecordingPolicyDto? policy = null;
        var fromServer = false;
        try
        {
            policy = await fetch(cancellationToken);
            fromServer = true;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await System.IO.File.WriteAllBytesAsync(file, JsonSerializer.SerializeToUtf8Bytes(policy, Json), cancellationToken);
        }
        catch (RecordingApiException e) when (e.IsTransient || e.StatusCode is System.Net.HttpStatusCode.NotFound)
        {
            if (System.IO.File.Exists(file))
            {
                try
                {
                    policy = JsonSerializer.Deserialize<RecordingPolicyDto>(await System.IO.File.ReadAllBytesAsync(file, cancellationToken), Json);
                }
                catch (JsonException)
                {
                    policy = null;
                }
            }
        }

        return (ToRedaction(policy, strictFromSettings), fromServer);
    }

    /// <summary>The server's policy as redaction rules; no policy at all means strict mode with the default detectors.</summary>
    public static RedactionPolicy ToRedaction(RecordingPolicyDto? policy, bool strictFromSettings)
    {
        if (policy is null)
        {
            return new RedactionPolicy { StrictMode = true };
        }

        var detectors = policy.Detectors is { } d
            ? new DetectionOptions
            {
                Emails = d.Emails,
                Phones = d.Phones,
                CardNumbers = d.CardNumbers,
                Ibans = d.Ibans,
                ApiKeys = d.ApiKeys,
                NationalIdFormats = d.NationalIdFormats,
                CustomPatterns = [.. d.Patterns.Where(p => SensitiveText.TryCompile(p.Pattern, out _)).Select(p => new CustomPattern(p.Id, p.Pattern))],
            }
            : DetectionOptions.Default;
        return new RedactionPolicy
        {
            StrictMode = policy.StrictMode || strictFromSettings,
            Detectors = detectors,
            WindowNames = policy.WindowNames,
            ControlNames = policy.ControlNames,
        };
    }

    private string File(Uri server, Guid? workspaceId)
    {
        var key = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(server.AbsoluteUri)))[..16];
        return Path.Combine(root, "policies", $"{key}-{workspaceId?.ToString("N") ?? "current"}.json");
    }
}
