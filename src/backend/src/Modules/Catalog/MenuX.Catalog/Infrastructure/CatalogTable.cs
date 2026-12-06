using MenuX.Infrastructure.Dynamo;

namespace MenuX.Catalog.Infrastructure;

/// <summary>
/// The Catalog module's table (doc 07 §3.1): items, modifier groups and catalog settings in the tenant's
/// root partition; GSI1 lists items by status, sorted by F6-normalized name. TenantIndex and WorkIndex are
/// added to every table by the provisioner (ADR-09, principle 13).
/// </summary>
public static class CatalogTable
{
    public const string Name = "catalog";

    public static DynamoTableDefinition Definition { get; } = new(Name, HasGsi1: true);
}
