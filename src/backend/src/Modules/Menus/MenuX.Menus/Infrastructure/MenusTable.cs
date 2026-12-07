using MenuX.Infrastructure.Dynamo;

namespace MenuX.Menus.Infrastructure;

/// <summary>
/// The Menu Authoring table (doc 07 §3.2): menu headers and location assignments in the tenant partition;
/// META, sections and placements in a per-menu partition <c>T#t#M#m</c>; GSI1 finds the placements of a
/// catalog item (M6, used by the F3 consumer). TenantIndex and WorkIndex are added to every table.
/// </summary>
public static class MenusTable
{
    public const string Name = "menus";

    public static DynamoTableDefinition Definition { get; } = new(Name, HasGsi1: true);
}
