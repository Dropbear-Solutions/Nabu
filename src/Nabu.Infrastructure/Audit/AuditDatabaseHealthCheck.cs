using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Nabu.Infrastructure.Audit;

/// <summary>DEP-07: the audit database answers; with the audit log switched off (<see cref="AuditOptions.Enabled"/>) there is none to ask.</summary>
internal sealed class AuditDatabaseHealthCheck(AuditDatabase audit, IOptions<AuditOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!options.Value.Enabled)
        {
            return HealthCheckResult.Healthy("The audit log is switched off (Audit:Enabled is false).");
        }

        return await audit.CanConnectAsync(cancellationToken)
            ? HealthCheckResult.Healthy()
            : new HealthCheckResult(context.Registration.FailureStatus);
    }
}
