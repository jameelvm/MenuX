using MenuX.Infrastructure.Export;
using MenuX.Infrastructure.Persistence;

namespace MenuX.Tenancy.Export;

/// <summary>Tenancy's part of a business's export: <c>tenancy.json</c> with the profile and the locations. Platform role, read only.</summary>
internal sealed class TenancyTenantExport(PlatformDataSource platform) : ITenantDataExport
{
    private const string Sql = """
        SELECT json_build_object(
            'business', json_build_object(
                'id', t.id, 'webAddress', t.slug, 'name', t.display_name, 'legalName', t.legal_name, 'type', t.business_type,
                'country', t.country_code, 'currency', t.default_currency, 'defaultLanguage', t.default_language,
                'languages', t.supported_languages, 'marketPack', t.market_pack, 'plan', t.plan_key, 'createdAt', t.created_at),
            'locations', coalesce((
                SELECT json_agg(json_build_object(
                    'id', l.id, 'webAddress', l.slug, 'name', l.name, 'type', l.location_type, 'timeZone', l.timezone, 'address', l.address,
                    'currency', l.currency, 'priceDisplay', l.price_display, 'status', l.status, 'createdAt', l.created_at) ORDER BY l.created_at, l.id)
                FROM tenancy.locations l WHERE l.tenant_id = t.id), '[]'))::text
        FROM tenancy.tenants t WHERE t.id = @t
        """;

    public string ModuleKey => "tenancy";

    public async Task ExportAsync(Guid tenantId, TenantExportArchive archive, CancellationToken cancellationToken)
    {
        await using var command = platform.DataSource.CreateCommand(Sql);
        command.Parameters.AddWithValue("t", tenantId);
        var json = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        await archive.AddJsonAsync($"{ModuleKey}.json", json, cancellationToken).ConfigureAwait(false);
    }
}
