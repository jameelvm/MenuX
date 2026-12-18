using MenuX.Infrastructure.Dynamo;

namespace MenuX.Publishing.Infrastructure;

/// <summary>
/// The Publishing table (doc 07 §3.3; ADR-10, accepted 2026-12-09): per-menu <c>CURRENT</c>, versions,
/// <c>ACTIVEJOB</c> lock and jobs in <c>T#t#M#m</c>; per-location <c>PUB#</c> index and <c>MANIFEST</c> state
/// in <c>T#t#L#l</c>. Publishing writes <c>OUTBOX</c> items here (principle 13),
/// drained by the DynamoDB outbox relay.
/// GSI1 is created now because a local table can't gain an index later; it lists QR codes and routes per
/// tenant. [D] The global key prefixes <c>QR#</c>/<c>ROUTE#</c> are registered with the QR/route slice, not
/// before: until then the writer accepts only <c>T#{tenant}</c> partitions here.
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
        new(Name, HasGsi1: true, HasOutbox: true);
}
