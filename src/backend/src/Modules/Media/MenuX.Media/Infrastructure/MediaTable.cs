using MenuX.Infrastructure.Dynamo;

namespace MenuX.Media.Infrastructure;

/// <summary>
/// The Media module's own table (doc 07 §3.5, X-1/TI-4): media assets (each asset item also carries its
/// upload session), the tenant's storage usage counters and outbox items. TenantIndex and the sparse
/// WorkIndex are added to every table by the provisioner; the WorkIndex is read only by the outbox relay.
/// </summary>
public static class MediaTable
{
    public const string Name = "media";

    /// <summary>The S3 bucket of the Media module (logical name; physical <c>{prefix}-media</c>).</summary>
    public const string Bucket = "media";

    public static DynamoTableDefinition Definition { get; } = new(Name, HasOutbox: true);
}
