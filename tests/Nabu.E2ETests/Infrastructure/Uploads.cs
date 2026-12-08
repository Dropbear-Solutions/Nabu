using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Nabu.E2ETests.Infrastructure;

/// <summary>A step as the extension uploaded it: its event (JSON) and its screenshot (PNG), if it had one.</summary>
public sealed record UploadedStep(string Path, JsonElement Event, byte[]? Image);

/// <summary>
/// PRV-04 (ADR 0047): what the extension sent to the server, byte for byte. The fixture's <see cref="RequestRecorder"/>
/// keeps a copy of every request body as it arrives, before the server reads it, so a test sees exactly what left the
/// browser: the multipart bodies of <c>PUT /api/v1/recordings/{id}/steps/{stepId}</c> (an event and a screenshot) and the
/// screenshots sent in chunks.
/// </summary>
internal static class Uploads
{
    /// <summary>Every step the extension uploaded with recording API v1.1, in the order the server received them.</summary>
    public static List<UploadedStep> Steps(NabuServer server)
    {
        var steps = new List<UploadedStep>();
        var chunks = new Dictionary<string, List<byte[]>>(StringComparer.Ordinal);
        foreach (var (path, body) in server.Requests.Requests)
        {
            if (!path.StartsWith("/api/v1/recordings/", StringComparison.Ordinal) || !path.Contains("/steps/", StringComparison.Ordinal))
            {
                continue;
            }

            if (path.EndsWith("/image", StringComparison.Ordinal))
            {
                var step = path[..^"/image".Length];
                (chunks.TryGetValue(step, out var list) ? list : chunks[step] = []).Add(body);
                continue;
            }

            var parts = Multipart(body);
            if (parts.TryGetValue("event", out var json))
            {
                steps.Add(new UploadedStep(path, JsonDocument.Parse(json).RootElement.Clone(), parts.GetValueOrDefault("image")));
            }
        }

        // NFR-07: a screenshot over 2 MB goes up in pieces after its step; put them together.
        return [.. steps.Select(s => s.Image is null && chunks.TryGetValue(s.Path, out var pieces) ? s with { Image = [.. pieces.SelectMany(p => p)] } : s)];
    }

    /// <summary>The parts of a multipart/form-data body, by name; the boundary is its first line.</summary>
    public static Dictionary<string, byte[]> Multipart(byte[] body)
    {
        var parts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var firstLine = Array.IndexOf(body, (byte)'\r');
        if (body.Length < 4 || body[0] != '-' || body[1] != '-' || firstLine < 0)
        {
            return parts;
        }

        var boundary = body.AsSpan(0, firstLine).ToArray();
        var position = 0;
        while (true)
        {
            var start = body.AsSpan(position).IndexOf(boundary);
            if (start < 0)
            {
                break;
            }

            var headersStart = position + start + boundary.Length + 2;
            var headersEnd = headersStart < body.Length ? body.AsSpan(headersStart).IndexOf("\r\n\r\n"u8) : -1;
            if (headersEnd < 0)
            {
                break;
            }

            var headers = Encoding.UTF8.GetString(body, headersStart, headersEnd);
            var contentStart = headersStart + headersEnd + 4;
            var next = body.AsSpan(contentStart).IndexOf(boundary);
            if (next < 0)
            {
                break;
            }

            var name = System.Text.RegularExpressions.Regex.Match(headers, "name=\"([^\"]+)\"").Groups[1].Value;
            parts[name] = body.AsSpan(contentStart, next - 2).ToArray();
            position = contentStart + next;
        }

        return parts;
    }

    /// <summary>
    /// The words Tesseract reads in an image (the program the server uses, PRV-10), with no confidence threshold, so the
    /// test sees everything that could be read, however faintly.
    /// </summary>
    public static async Task<string> ReadTextAsync(byte[] png)
    {
        using var process = Process.Start(new ProcessStartInfo("tesseract", ["stdin", "stdout", "--psm", "11"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.StandardInput.BaseStream.WriteAsync(png, TestContext.Current.CancellationToken);
        process.StandardInput.Close();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        process.ExitCode.Should().Be(0, "Tesseract must be installed for this test (PRV-10)");
        return await output;
    }

    /// <summary>Letters and digits only, in upper case: how a value and what OCR read are compared.</summary>
    public static string Normalise(string text) => new([.. text.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)]);

    /// <summary>Each step of a guide (not section headings), as "text | typed value", in order.</summary>
    public static async Task<List<string>> StepTextsAsync(NabuServer server, Guid guideId)
    {
        await using var connection = new SqlConnection(server.Services.GetRequiredService<IConfiguration>().GetConnectionString("Default"));
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand("SELECT InstructionText + ' | ' + ISNULL(TypedValue, '') FROM Steps WHERE GuideId = @id AND Kind = 0 ORDER BY SortOrder", connection);
        command.Parameters.AddWithValue("@id", guideId);
        var steps = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            steps.Add(reader.GetString(0));
        }

        return steps;
    }
}
