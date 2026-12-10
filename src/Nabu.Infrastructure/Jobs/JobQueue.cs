using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Nabu.Core.Jobs;
using Nabu.Infrastructure.Data;

namespace Nabu.Infrastructure.Jobs;

/// <summary>Stages jobs in the current <see cref="NabuDbContext"/>; they are written when the caller saves.</summary>
internal sealed class JobQueue(NabuDbContext db, TimeProvider clock, IDataProtectionProvider dataProtection) : IJobQueue
{
    internal const string ProtectionPurpose = "Nabu.Jobs.Payload.v1";

    public Job Enqueue<TPayload>(TPayload payload, DateTime? runAfterUtc = null, Guid? workspaceId = null)
        where TPayload : IJobPayload
    {
        ArgumentNullException.ThrowIfNull(payload);
        var now = clock.GetUtcNow().UtcDateTime;
        var json = JsonSerializer.Serialize(payload, JobSerializer.Options);
        var job = new Job
        {
            Type = TPayload.JobType,
            PayloadJson = TPayload.IsSensitive ? dataProtection.CreateProtector(ProtectionPurpose).Protect(json) : json,
            PayloadProtected = TPayload.IsSensitive,
            MaxAttempts = TPayload.MaxAttempts,
            RunAfterUtc = runAfterUtc ?? now,
            CreatedUtc = now,
            WorkspaceId = workspaceId,
        };
        db.Add(job);
        return job;
    }
}
