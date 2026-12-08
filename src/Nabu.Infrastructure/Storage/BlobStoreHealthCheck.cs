using Microsoft.Extensions.Diagnostics.HealthChecks;
using Nabu.Core.Storage;

namespace Nabu.Infrastructure.Storage;

/// <summary>DEP-07: the readiness probe writes, reads back and deletes a small probe blob.</summary>
internal sealed class BlobStoreHealthCheck(IBlobStore blobStore) : IHealthCheck
{
    private static readonly byte[] Probe = "nabu-health"u8.ToArray();

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var key = $"health/{Guid.NewGuid():N}.bin";
        try
        {
            using (var input = new MemoryStream(Probe))
            {
                await blobStore.PutAsync(key, input, cancellationToken);
            }

            await using var read = await blobStore.OpenReadAsync(key, cancellationToken);
            if (read is null)
            {
                return HealthCheckResult.Unhealthy("The probe blob could not be read back.");
            }

            using var copy = new MemoryStream();
            await read.CopyToAsync(copy, cancellationToken);
            return copy.ToArray().AsSpan().SequenceEqual(Probe)
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("The probe blob was read back with different content.");
        }
#pragma warning disable CA1031 // A health check reports every failure instead of throwing.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return HealthCheckResult.Unhealthy("The blob store is not writable.", ex);
        }
        finally
        {
            try
            {
                await blobStore.DeleteAsync(key, CancellationToken.None);
            }
#pragma warning disable CA1031
            catch
#pragma warning restore CA1031
            {
                // Best effort clean-up.
            }
        }
    }
}
