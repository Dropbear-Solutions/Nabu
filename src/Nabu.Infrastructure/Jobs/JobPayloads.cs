using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Nabu.Core.Permissions;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Jobs;

/// <summary>
/// NFR-08: reads the IDs that job payloads name (<c>{"recordingId": "…"}</c>, as <see cref="JobSerializer"/> writes
/// them). Clean-ups use it to leave alone what a job put back in the queue is about to work on. Encrypted payloads name
/// nothing.
/// </summary>
internal static class JobPayloads
{
    /// <summary>
    /// The IDs that <paramref name="property"/> names in the payloads of the jobs of <paramref name="jobType"/> that are
    /// waiting or running.
    /// </summary>
    public static async Task<HashSet<Guid>> WaitingIdsAsync(NabuDbContext db, string jobType, string property, CancellationToken cancellationToken)
    {
        // ISJSON first: JSON_VALUE fails on text that is not JSON, such as an encrypted payload.
        var ids = await db.Database.SqlQueryRaw<Guid?>(
                """
                SELECT TRY_CONVERT(uniqueidentifier, CASE WHEN ISJSON([PayloadJson]) = 1 THEN JSON_VALUE([PayloadJson], @path) END) AS [Value]
                FROM [Jobs]
                WHERE [Type] = @type AND [Status] IN (0, 1)
                """,
                new SqlParameter("@type", SqlDbType.NVarChar, 100) { Value = jobType },
                new SqlParameter("@path", SqlDbType.NVarChar, 200) { Value = "$." + property })
            .ToListAsync(cancellationToken);
        return [.. ids.OfType<Guid>()];
    }

    /// <summary>The item type a payload's <c>type</c> names (written as its number), if it names one.</summary>
    public static ItemType? ItemTypeIn(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var number)
                && Enum.IsDefined((ItemType)number)
                ? (ItemType)number
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The ID <paramref name="property"/> names in a payload's JSON, if it names one.</summary>
    public static Guid? IdIn(string payloadJson, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String
                && value.TryGetGuid(out var id)
                ? id
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
