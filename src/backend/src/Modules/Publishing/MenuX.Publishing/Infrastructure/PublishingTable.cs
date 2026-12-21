using MenuX.Infrastructure.Dynamo;

namespace MenuX.Publishing.Infrastructure;

/// <summary>
/// The Publishing table (doc 07 §3.3; ADR-10, accepted 2026-12-09): per-menu <c>CURRENT</c>, versions,
/// <c>ACTIVEJOB</c> lock and jobs in <c>T#t#M#m</c>; per-location <c>PUB#</c> index and <c>MANIFEST</c> state
/// in <c>T#t#L#l</c>. Publishing writes <c>OUTBOX</c> items here (principle 13),
/// drained by the DynamoDB outbox relay.
/// GSI1 lists QR codes and routes per tenant. The global key prefixes <c>QR#</c>/<c>ROUTE#</c> (public lookups by code
/// or slug, doc 07 §4) are registered since slice 6e; the writer changes such an item only for the tenant that owns it.
/// </summary>
public static class PublishingTable
{
    public const string Name = "publishing";

    /// <summary>
    /// The public data bucket (logical name; doc 06 §6.1): snapshots at <c>data/t/{tenantId}/snapshots/{sha256}.json</c>,
    /// manifests from slice 5d. Served through CloudFront in the AWS phase.
    /// </summary>
    public const string PublicDataBucket = "public-data";

    public static DynamoTableDefinition Definition { get; } =
        new(Name, HasGsi1: true, GlobalKeyPrefixes: ["QR#", "ROUTE#"], HasOutbox: true);
}
