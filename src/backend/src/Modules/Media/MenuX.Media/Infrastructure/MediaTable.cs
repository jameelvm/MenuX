using MenuX.Infrastructure.Dynamo;

namespace MenuX.Media.Infrastructure;

/// <summary>
/// The Media module's own table (doc 07 §3.5, X-1/TI-4): upload sessions, media assets and outbox events.
/// TenantIndex and the sparse WorkIndex are added to every table by the provisioner.
/// </summary>
public static class MediaTable
{
    public const string Name = "media";

    public static DynamoTableDefinition Definition { get; } = new(Name);
}
