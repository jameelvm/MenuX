using System.Text.RegularExpressions;
using MenuX.Audit.Contracts;
using MenuX.Identity.Contracts;
using MenuX.Infrastructure.Persistence;
using MenuX.Infrastructure.Tenancy;
using MenuX.Infrastructure.Web;
using MenuX.Tenancy.Contracts;
using MenuX.Tenancy.Deletion;
using MenuX.Tenancy.Domain;
using MenuX.Tenancy.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MenuX.Tenancy.Endpoints;

/// <summary>Tenancy settings. HomeRegion: ADR-17 is still Proposed; the default is an assumption for local/test use.</summary>
public sealed class TenancyOptions
{
    public const string Section = "Tenancy";

    public string HomeRegion { get; set; } = "us-east-1";
}

/// <summary>Tenant self-service signup, tenant profile and locations (FR-TEN-01, FR-TEN-04).</summary>
public static partial class TenancyEndpoints
{
    // [D] Reserved slugs: words used by MenuX routes or likely to mislead guests.
    private static readonly HashSet<string> ReservedSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin", "api", "app", "bff", "www", "menux", "support", "help", "static", "assets", "q", "m", "login", "signup",
    };

    private static readonly HashSet<string> BusinessTypes = new(StringComparer.Ordinal) { "restaurant", "hotel", "cafe", "shop", "other" };

    public static IEndpointRouteBuilder MapTenancyEndpoints(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var tenancy = api.MapGroup(string.Empty).WithTags("Tenancy");
        tenancy.MapGet("/me/tenants", ListMyTenantsAsync)
            .WithName("ListMyTenants").WithSummary("Tenants the signed-in user belongs to (tenant picker)")
            .Produces<List<TenantSummary>>();
        tenancy.MapPost("/tenants", CreateTenantAsync)
            .WithName("CreateTenant").WithSummary("Self-service signup: create a tenant and become its Owner (verified email required)")
            .Produces<TenantResponse>(StatusCodes.Status201Created).ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        tenancy.MapGet("/tenant", GetTenantAsync).RequireTenant()
            .WithName("GetTenant").WithSummary("The selected tenant's profile")
            .Produces<TenantResponse>();
        tenancy.MapPut("/tenant", UpdateTenantAsync).RequirePermission(Permissions.TenantManage)
            .WithName("UpdateTenant").WithSummary("Update the selected tenant's profile")
            .Produces<TenantResponse>().ProducesValidationProblem();
        tenancy.MapPut("/tenant/deletion", RequestDeletionAsync).RequirePermission(Permissions.TenantDelete).AllowWhileReadOnly()
            .WithName("RequestTenantDeletion").WithSummary("Request deletion of the business, confirmed by its exact name; its menus go offline and it can be cancelled until erasing starts")
            .Produces<TenantResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        tenancy.MapDelete("/tenant/deletion", CancelDeletionAsync).RequirePermission(Permissions.TenantDelete).AllowWhileReadOnly()
            .WithName("CancelTenantDeletion").WithSummary("Cancel a requested deletion; a suspended business stays suspended")
            .Produces<TenantResponse>().ProducesProblem(StatusCodes.Status409Conflict);
        tenancy.MapTenantExportEndpoints();
        tenancy.MapGet("/locations", ListLocationsAsync).RequireTenant()
            .WithName("ListLocations").WithSummary("Locations of the selected tenant (limited to the member's location scope)")
            .Produces<List<LocationResponse>>();
        tenancy.MapGet("/locations/{locationId:guid}", GetLocationAsync).RequireTenant()
            .WithName("GetLocation").WithSummary("One location of the selected tenant")
            .Produces<LocationResponse>();
        tenancy.MapPost("/locations", CreateLocationAsync).RequirePermission(Permissions.LocationManage)
            .WithName("CreateLocation").WithSummary("Add a location (outlet) to the selected tenant")
            .Produces<LocationResponse>(StatusCodes.Status201Created).ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        tenancy.MapPut("/locations/{locationId:guid}", UpdateLocationAsync).RequirePermission(Permissions.LocationManage)
            .WithName("UpdateLocation").WithSummary("Update a location")
            .Produces<LocationResponse>().ProducesValidationProblem();
        return api;
    }

    public sealed record TenantSummary(Guid Id, string Slug, string DisplayName, string Status);

    public sealed record TenantResponse(
        Guid Id, string Slug, string LegalName, string DisplayName, string BusinessType, string CountryCode,
        string DefaultCurrency, string DefaultLanguage, IReadOnlyList<string> SupportedLanguages, string Status,
        string PlanKey, string MarketPack, string SubscriptionStatus, DateTimeOffset? TrialEndsAt, bool Suspended, TenantDeletionDto? Deletion);

    /// <summary>A requested deletion: erasing starts after <c>eraseAfter</c>, until then it can be cancelled.</summary>
    public sealed record TenantDeletionDto(DateTimeOffset RequestedAt, DateTimeOffset EraseAfter);

    /// <summary>The exact business name, typed by the owner (D8-1).</summary>
    public sealed record RequestDeletionRequest(string? BusinessName);

    public sealed record CreateTenantRequest(
        string? Slug, string? DisplayName, string? LegalName, string? BusinessType, string? CountryCode, IReadOnlyList<string>? SupportedLanguages);

    public sealed record UpdateTenantRequest(string? DisplayName, string? LegalName, IReadOnlyList<string>? SupportedLanguages);

    public sealed record LocationResponse(Guid Id, string Slug, string Name, string? LocationType, string Timezone, string Currency, string Status, PriceDisplayDto PriceDisplay);

    public sealed record CreateLocationRequest(string? Slug, string? Name, string? LocationType, string? Timezone, string? Currency, PriceDisplayDto? PriceDisplay = null);

    public sealed record UpdateLocationRequest(string? Name, string? LocationType, string? Timezone, string? Status, PriceDisplayDto? PriceDisplay = null);

    /// <summary>
    /// The location's tax setting and price note (D7-9). <c>taxInclusive</c> is null until the owner chooses; guests then
    /// see no tax statement. In an update the whole object replaces the stored one; leave it out to keep that.
    /// </summary>
    public sealed record PriceDisplayDto(bool? TaxInclusive, Dictionary<string, string>? PriceNote);

    // ---------------------------------------------------------------- tenants

    /// <summary>Tenant picker: the tenants where the signed-in user has an active membership.</summary>
    private static async Task<IResult> ListMyTenantsAsync(TenancyDbContext db, CancellationToken ct)
    {
        var tenants = await db.Tenants.OrderBy(t => t.DisplayName)
            .Select(t => new TenantSummary(t.Id, t.Slug, t.DisplayName, t.Status)).ToListAsync(ct);
        return Results.Ok(tenants);
    }

    /// <summary>
    /// Self-service signup (product owner, 2026-11-23): a signed-in user with a verified email creates a
    /// tenant and becomes its Owner. Tenant, owner membership and audit event commit in one transaction.
    /// </summary>
    private static async Task<IResult> CreateTenantAsync(
        CreateTenantRequest request, ITenantContext current, IIdentityApi identity, IServiceScopeFactory scopes,
        IOptions<TenancyOptions> options, IOptions<TenantDeletionOptions> deletion, CancellationToken ct)
    {
        if (current.UserId is not Guid userId)
        {
            return Results.Unauthorized();
        }

        if (current.TenantId is not null)
        {
            return Problem(StatusCodes.Status400BadRequest, "Don't send X-Tenant-Id when creating a tenant.");
        }

        var errors = ValidateCreate(request);
        if (errors is not null)
        {
            return Results.ValidationProblem(errors);
        }

        // API-side email verification check (the identity provider enforces it as well).
        if (!await identity.HasVerifiedEmailAsync(userId, ct))
        {
            return Problem(StatusCodes.Status403Forbidden, "Verify your email address before creating a business.");
        }

        var pack = MarketPacks.ForCountry(request.CountryCode!);
        var tenantId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant
        {
            Id = tenantId,
            Slug = request.Slug!.Trim().ToLowerInvariant(),
            DisplayName = request.DisplayName!.Trim(),
            LegalName = string.IsNullOrWhiteSpace(request.LegalName) ? request.DisplayName!.Trim() : request.LegalName.Trim(),
            BusinessType = request.BusinessType!,
            CountryCode = pack.CountryCode,
            DefaultCurrency = pack.Currency,
            DefaultLanguage = pack.DefaultLanguage,
            SupportedLanguages = NormalizeLanguages(request.SupportedLanguages, pack),
            Status = "active",
            PlanKey = "pilot",
            MarketPack = pack.Key,
            HomeRegion = options.Value.HomeRegion,
            SubscriptionStatus = "none",
            CreatedBy = userId,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // The new tenant gets its own unit of work, with the tenant context set to the new tenant, so
        // Row-Level Security admits exactly these inserts.
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>().Apply(new TenantContextValues(tenantId, userId));
        var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        db.Tenants.Add(tenant);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problem(StatusCodes.Status409Conflict, "That web address (slug) is already taken.");
        }

        await scope.ServiceProvider.GetRequiredService<IIdentityApi>().AddOwnerMembershipAsync(tenantId, userId, ct);
        await scope.ServiceProvider.GetRequiredService<IAuditLog>().RecordAsync(
            new AuditEntry("tenant.created", "tenant", tenantId.ToString(),
                new Dictionary<string, string?> { ["slug"] = tenant.Slug, ["marketPack"] = tenant.MarketPack }), ct);
        await scope.ServiceProvider.GetRequiredService<PostgresUnitOfWork>().CommitAsync(ct);

        return Results.Created("/api/tenant", ToResponse(tenant, deletion.Value));
    }

    private static async Task<IResult> GetTenantAsync(
        TenancyDbContext db, ITenantContext tenant, IOptions<TenantDeletionOptions> deletion, CancellationToken ct)
    {
        var entity = await db.Tenants.SingleOrDefaultAsync(t => t.Id == tenant.TenantId, ct);
        return entity is null ? Results.NotFound() : Results.Ok(ToResponse(entity, deletion.Value));
    }

    private static async Task<IResult> UpdateTenantAsync(
        UpdateTenantRequest request, TenancyDbContext db, ITenantContext tenant, IAuditLog audit,
        IOptions<TenantDeletionOptions> deletion, CancellationToken ct)
    {
        var entity = await db.Tenants.SingleOrDefaultAsync(t => t.Id == tenant.TenantId, ct);
        if (entity is null)
        {
            return Results.NotFound();
        }

        var errors = new Dictionary<string, string[]>();
        if (request.DisplayName is not null && !IsLength(request.DisplayName, 1, 100))
        {
            errors["displayName"] = ["1–100 characters."];
        }

        if (request.LegalName is not null && !IsLength(request.LegalName, 1, 200))
        {
            errors["legalName"] = ["1–200 characters."];
        }

        if (request.SupportedLanguages is not null)
        {
            var languages = request.SupportedLanguages.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).Distinct(StringComparer.Ordinal).ToList();
            if (languages.Count is < 1 or > 5 || !languages.Contains(entity.DefaultLanguage, StringComparer.Ordinal))
            {
                errors["supportedLanguages"] = [$"1–5 languages, including the default language {entity.DefaultLanguage} (U5)."];
            }
            else
            {
                entity.SupportedLanguages = [.. languages];
            }
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        entity.DisplayName = request.DisplayName?.Trim() ?? entity.DisplayName;
        entity.LegalName = request.LegalName?.Trim() ?? entity.LegalName;
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new AuditEntry("tenant.updated", "tenant", entity.Id.ToString()), ct);
        return Results.Ok(ToResponse(entity, deletion.Value));
    }

    // ---------------------------------------------------------------- deletion request (D8-1, D8-4)

    /// <summary>
    /// Starts the grace period. Works for a suspended business too, whose suspension stays. Asking again changes
    /// nothing: the 30 days don't start over. The status trigger writes the event that takes the menus offline.
    /// </summary>
    private static async Task<IResult> RequestDeletionAsync(
        RequestDeletionRequest request, TenancyDbContext db, ITenantContext tenant, IAuditLog audit,
        IOptions<TenantDeletionOptions> deletion, CancellationToken ct)
    {
        var (entity, refusal) = await LockForDeletionChangeAsync(db, tenant, ct);
        if (entity is null)
        {
            return refusal!;
        }

        // The same name typed on another keyboard can be composed differently (é, Arabic marks); nothing else is relaxed.
        if (request.BusinessName is null
            || !string.Equals(request.BusinessName.Normalize(), entity.DisplayName.Normalize(), StringComparison.Ordinal))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["businessName"] = ["Type the exact name of the business to confirm."] });
        }

        if (DeletionStarted(entity) is { } started)
        {
            return started;
        }

        if (entity.Status == TenantStatuses.Pending)
        {
            return Problem(StatusCodes.Status409Conflict, "The business isn't active yet.");
        }

        if (entity.DeletionRequestedAt is null)
        {
            entity.DeletionRequestedAt = entity.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveAndReloadAsync(db, entity, ct);
            await audit.RecordAsync(new AuditEntry("tenant.deletion_requested", "tenant", entity.Id.ToString(),
                new Dictionary<string, string?> { ["suspended"] = entity.SuspendedAt is null ? "false" : "true" }), ct);
        }

        return Results.Ok(ToResponse(entity, deletion.Value));
    }

    /// <summary>Withdraws the request: back to active, or to suspended if a suspension applies (D8-4).</summary>
    private static async Task<IResult> CancelDeletionAsync(
        TenancyDbContext db, ITenantContext tenant, IAuditLog audit, IOptions<TenantDeletionOptions> deletion, CancellationToken ct)
    {
        var (entity, refusal) = await LockForDeletionChangeAsync(db, tenant, ct);
        if (entity is null)
        {
            return refusal!;
        }

        if (DeletionStarted(entity) is { } started)
        {
            return started;
        }

        if (entity.DeletionRequestedAt is not null)
        {
            entity.DeletionRequestedAt = null;
            entity.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveAndReloadAsync(db, entity, ct);
            await audit.RecordAsync(new AuditEntry("tenant.deletion_cancelled", "tenant", entity.Id.ToString(),
                new Dictionary<string, string?> { ["status"] = entity.Status }), ct);
        }

        return Results.Ok(ToResponse(entity, deletion.Value));
    }

    /// <summary>
    /// The business, locked until the request ends, so a request, a cancellation and the start of erasing
    /// happen one after the other. A member limited to some locations can't decide about the whole business (D5-8).
    /// </summary>
    private static async Task<(Tenant? Tenant, IResult? Refusal)> LockForDeletionChangeAsync(
        TenancyDbContext db, ITenantContext tenant, CancellationToken ct)
    {
        if (tenant.LocationScope is not null)
        {
            return (null, Problem(StatusCodes.Status403Forbidden, "Only an owner of the whole business can do this."));
        }

        var id = tenant.TenantId;
        var entity = await db.Tenants.FromSql($"SELECT * FROM tenancy.tenants WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(ct);
        return entity is null ? (null, Results.NotFound()) : (entity, null);
    }

    private static IResult? DeletionStarted(Tenant tenant) =>
        tenant.Status is TenantStatuses.Deleting or TenantStatuses.Deleted
            ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The business is already being erased.",
                extensions: new Dictionary<string, object?> { ["code"] = "deletion_started" })
            : null;

    private static async Task SaveAndReloadAsync(TenancyDbContext db, Tenant entity, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await db.Entry(entity).ReloadAsync(ct); // the status is derived by the database
    }

    // ---------------------------------------------------------------- locations

    private static async Task<IResult> ListLocationsAsync(TenancyDbContext db, ITenantContext tenant, CancellationToken ct)
    {
        var query = db.Locations.AsQueryable();
        if (tenant.LocationScope is { } scope)
        {
            query = query.Where(l => scope.Contains(l.Id));
        }

        var locations = await query.OrderBy(l => l.Name).ToListAsync(ct);
        return Results.Ok(locations.Select(ToResponse));
    }

    private static async Task<IResult> GetLocationAsync(Guid locationId, TenancyDbContext db, ITenantContext tenant, CancellationToken ct)
    {
        if (!tenant.CanAccessLocation(locationId))
        {
            return Results.NotFound();
        }

        var location = await db.Locations.SingleOrDefaultAsync(l => l.Id == locationId, ct);
        return location is null ? Results.NotFound() : Results.Ok(ToResponse(location));
    }

    private static async Task<IResult> CreateLocationAsync(
        CreateLocationRequest request, TenancyDbContext db, ITenantContext tenant, IAuditLog audit, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!IsSlug(request.Slug))
        {
            errors["slug"] = ["3–50 characters: lowercase letters, digits and hyphens."];
        }

        if (request.Name is null || !IsLength(request.Name, 1, 100))
        {
            errors["name"] = ["1–100 characters."];
        }

        if (!IsTimezone(request.Timezone))
        {
            errors["timezone"] = ["An IANA time zone such as America/New_York."];
        }

        var parent = await db.Tenants.SingleAsync(t => t.Id == tenant.TenantId, ct);
        var priceDisplay = PriceDisplay(request.PriceDisplay, parent, errors);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var now = DateTimeOffset.UtcNow;
        var location = new Location
        {
            TenantId = parent.Id,
            Id = Guid.CreateVersion7(),
            Slug = request.Slug!.Trim().ToLowerInvariant(),
            Name = request.Name!.Trim(),
            LocationType = string.IsNullOrWhiteSpace(request.LocationType) ? null : request.LocationType.Trim(),
            Timezone = request.Timezone!,
            Currency = string.IsNullOrWhiteSpace(request.Currency) ? parent.DefaultCurrency : request.Currency.Trim().ToUpperInvariant(),
            Status = "active",
            PriceDisplay = (priceDisplay ?? LocationPriceDisplay.None).ToJson(),
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Locations.Add(location);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problem(StatusCodes.Status409Conflict, "A location with that slug already exists.");
        }

        await audit.RecordAsync(new AuditEntry("location.created", "location", location.Id.ToString(),
            new Dictionary<string, string?> { ["slug"] = location.Slug }), ct);
        return Results.Created($"/api/locations/{location.Id}", ToResponse(location));
    }

    private static async Task<IResult> UpdateLocationAsync(
        Guid locationId, UpdateLocationRequest request, TenancyDbContext db, ITenantContext tenant, IAuditLog audit, CancellationToken ct)
    {
        if (!tenant.CanAccessLocation(locationId))
        {
            return Results.NotFound();
        }

        var location = await db.Locations.SingleOrDefaultAsync(l => l.Id == locationId, ct);
        if (location is null)
        {
            return Results.NotFound();
        }

        var errors = new Dictionary<string, string[]>();
        if (request.Name is not null && !IsLength(request.Name, 1, 100))
        {
            errors["name"] = ["1–100 characters."];
        }

        if (request.Timezone is not null && !IsTimezone(request.Timezone))
        {
            errors["timezone"] = ["An IANA time zone such as America/New_York."];
        }

        if (request.Status is not null && request.Status is not ("active" or "inactive"))
        {
            errors["status"] = ["active or inactive."];
        }

        LocationPriceDisplay? priceDisplay = null;
        if (request.PriceDisplay is not null)
        {
            priceDisplay = PriceDisplay(request.PriceDisplay, await db.Tenants.SingleAsync(t => t.Id == tenant.TenantId, ct), errors);
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        location.Name = request.Name?.Trim() ?? location.Name;
        location.LocationType = request.LocationType is null ? location.LocationType : (request.LocationType.Trim() is { Length: > 0 } t ? t : null);
        location.Timezone = request.Timezone ?? location.Timezone;
        location.Status = request.Status ?? location.Status;
        location.PriceDisplay = priceDisplay?.ToJson() ?? location.PriceDisplay;
        location.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new AuditEntry("location.updated", "location", location.Id.ToString()), ct);
        return Results.Ok(ToResponse(location));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>[A] Longest price note per language: a footnote, not a text page.</summary>
    private const int MaxPriceNoteLength = 300;

    /// <summary>The validated setting; blank notes are dropped, only the business's languages are accepted.</summary>
    private static LocationPriceDisplay? PriceDisplay(PriceDisplayDto? dto, Tenant tenant, Dictionary<string, string[]> errors)
    {
        if (dto is null)
        {
            return null;
        }

        var note = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (language, value) in dto.PriceNote ?? [])
        {
            if (!tenant.SupportedLanguages.Contains(language, StringComparer.Ordinal))
            {
                errors["priceDisplay.priceNote"] = [$"Language '{language}' is not one of the business's languages ({string.Join(", ", tenant.SupportedLanguages)})."];
                return null;
            }

            var text = value?.Trim() ?? string.Empty;
            if (text.Length > MaxPriceNoteLength)
            {
                errors["priceDisplay.priceNote"] = [$"At most {MaxPriceNoteLength} characters per language."];
                return null;
            }

            if (text.Length > 0)
            {
                note[language] = text;
            }
        }

        return new LocationPriceDisplay(dto.TaxInclusive, note);
    }

    private static Dictionary<string, string[]>? ValidateCreate(CreateTenantRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (!IsSlug(request.Slug) || ReservedSlugs.Contains(request.Slug!.Trim()))
        {
            errors["slug"] = ["3–50 characters: lowercase letters, digits and hyphens; not a reserved word."];
        }

        if (request.DisplayName is null || !IsLength(request.DisplayName, 1, 100))
        {
            errors["displayName"] = ["1–100 characters."];
        }

        if (request.LegalName is not null && request.LegalName.Length > 0 && !IsLength(request.LegalName, 1, 200))
        {
            errors["legalName"] = ["Up to 200 characters."];
        }

        if (request.BusinessType is null || !BusinessTypes.Contains(request.BusinessType))
        {
            errors["businessType"] = ["restaurant, hotel, cafe, shop or other."];
        }

        if (request.CountryCode is null || !MarketPacks.IsSupportedCountry(request.CountryCode))
        {
            errors["countryCode"] = ["Supported countries: US (pilot), AE."];
        }

        return errors.Count == 0 ? null : errors;
    }

    private static string[] NormalizeLanguages(IReadOnlyList<string>? requested, MarketPack pack)
    {
        var languages = (requested ?? pack.Languages).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim())
            .Prepend(pack.DefaultLanguage).Distinct(StringComparer.Ordinal).Take(5).ToArray();
        return languages;
    }

    private static bool IsSlug(string? slug) => slug is not null && SlugPattern().IsMatch(slug.Trim());

    private static bool IsLength(string value, int min, int max) => value.Trim().Length >= min && value.Trim().Length <= max;

    private static bool IsTimezone(string? timezone) =>
        !string.IsNullOrWhiteSpace(timezone) && timezone.Contains('/', StringComparison.Ordinal)
        && TimeZoneInfo.TryFindSystemTimeZoneById(timezone, out _);

    private static IResult Problem(int status, string title) => Results.Problem(statusCode: status, title: title);

    private static TenantResponse ToResponse(Tenant t, TenantDeletionOptions deletion) => new(
        t.Id, t.Slug, t.LegalName, t.DisplayName, t.BusinessType, t.CountryCode, t.DefaultCurrency, t.DefaultLanguage,
        t.SupportedLanguages, t.Status, t.PlanKey, t.MarketPack, t.SubscriptionStatus, t.TrialEndsAt,
        t.SuspendedAt is not null, t.DeletionRequestedAt is { } at ? new TenantDeletionDto(at, at + deletion.GracePeriod) : null);

    private static LocationResponse ToResponse(Location l)
    {
        var display = LocationPriceDisplay.Parse(l.PriceDisplay);
        return new(l.Id, l.Slug, l.Name, l.LocationType, l.Timezone, l.Currency, l.Status,
            new PriceDisplayDto(display.TaxInclusive, new Dictionary<string, string>(display.Note, StringComparer.Ordinal)));
    }

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{1,48})[a-z0-9]\z")]
    private static partial Regex SlugPattern();
}
