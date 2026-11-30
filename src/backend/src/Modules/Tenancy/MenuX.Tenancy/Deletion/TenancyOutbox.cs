using MenuX.Infrastructure.Messaging;
using MenuX.Tenancy.Contracts;

namespace MenuX.Tenancy.Deletion;

/// <summary>The Tenancy module's outbox and inbox live in the <c>tenancy</c> schema (migration 0003).</summary>
public static class TenancyOutbox
{
    public const string Schema = "tenancy";
}

/// <summary>Tenant status for the SQS consumer's tenant gate (ADR-18 §8).</summary>
internal sealed class TenantStatusReader(ITenancyApi tenancy) : ITenantStatusReader
{
    public async Task<string?> GetStatusAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        (await tenancy.GetTenantStateAsync(tenantId, cancellationToken).ConfigureAwait(false))?.Status;
}
