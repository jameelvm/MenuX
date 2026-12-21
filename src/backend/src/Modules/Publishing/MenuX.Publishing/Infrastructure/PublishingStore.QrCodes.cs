using System.Globalization;
using Amazon.DynamoDBv2.Model;
using MenuX.Infrastructure.Dynamo;
using MenuX.Infrastructure.Messaging;
using MenuX.Publishing.Domain;

namespace MenuX.Publishing.Infrastructure;

/// <summary>
/// The job message that writes one public QR or route file (identifiers only): <c>Kind</c> <c>qr</c> with the code, or
/// <c>route</c> with <c>{tenantSlug}/{locationSlug}</c>.
/// </summary>
public sealed record PublicRouteProjectMessage(string Kind, string Key);

/// <summary>The outcome of a QR code creation in the store.</summary>
public enum QrCreateOutcome
{
    Created,
    Replayed,
    KeyReused,
    CodeTaken,
}

/// <summary>A stored create idempotency key (D6-20; as D5-11 for publish requests): the code it created.</summary>
public sealed record QrIdempotencyRecord(string Code, Guid UserId, string RequestHash, DateTimeOffset ExpiresAt);

/// <summary>
/// QR codes and public routes (doc 07 §3.3, P1, P2, P3, P7; slice 6e, D6-20). <c>QR#{code}</c> and
/// <c>ROUTE#{tenantSlug}#{locationSlug}</c> are global partitions (registered prefixes) that still carry the tenant
/// tags; the writer requires that an existing one belongs to the current tenant for any change. While a public file
/// waits to be written the item is on the WorkIndex (<c>WORK#PROJ</c>, sort key <c>{time}#{tenantId}</c>, so the
/// reconciler knows the tenant); the clear is conditional on the revision that was written.
/// </summary>
public sealed partial class PublishingStore
{
    /// <summary>Message type of a QR or route file write on the <c>publishing</c> queue.</summary>
    public const string MessagePublicRouteProject = "publishing.public_route_project";

    public const string ProjectionWorkPartition = "WORK#PROJ";
    public const string QrPrefix = "QR";
    public const string RoutePrefix = "ROUTE";
    public const string ProjectQr = "qr";
    public const string ProjectRoute = "route";

    private const string QrIdempotencyPrefix = "QRIDEMP";

    public static DynamoItemKey QrKey(string code) => new(DynamoKeys.Key(QrPrefix, code), QrPrefix);

    public static DynamoItemKey RouteKey(string tenantSlug, string locationSlug) => new(DynamoKeys.Key(RoutePrefix, tenantSlug, locationSlug), RoutePrefix);

    // ---------------------------------------------------------------- reads

    /// <summary>The code if it exists and belongs to the current tenant (P1); null otherwise, also for another tenant's code.</summary>
    public async Task<QrCode?> GetQrCodeAsync(string code, CancellationToken ct) =>
        QrCodes.IsWellFormed(code) && await GetAsync(QrKey(code), ct).ConfigureAwait(false) is { } item && OwnedByTenant(item)
            ? ToQrCode(item)
            : null;

    /// <summary>The location's codes, newest first (P2; GSI1, eventually consistent).</summary>
    public async Task<IReadOnlyList<QrCode>> ListQrCodesAsync(Guid locationId, CancellationToken ct)
    {
        var keys = await QueryGsi1Async($"{QrPrefix}#{locationId:D}#", ct).ConfigureAwait(false);
        var codes = new List<QrCode>();
        foreach (var pk in keys)
        {
            if (await GetAsync(new DynamoItemKey(pk, QrPrefix), ct).ConfigureAwait(false) is { } item && OwnedByTenant(item))
            {
                codes.Add(ToQrCode(item));
            }
        }

        return [.. codes.OrderByDescending(c => c.CreatedAt).ThenBy(c => c.Code, StringComparer.Ordinal)];
    }

    /// <summary>Partition keys of every <c>QR#</c> and <c>ROUTE#</c> item of the tenant (GSI1), for a rebuild.</summary>
    public async Task<IReadOnlyList<DynamoItemKey>> ListPublicRouteItemsAsync(CancellationToken ct)
    {
        var qr = await QueryGsi1Async($"{QrPrefix}#", ct).ConfigureAwait(false);
        var routes = await QueryGsi1Async($"{RoutePrefix}#", ct).ConfigureAwait(false);
        return [.. qr.Select(pk => new DynamoItemKey(pk, QrPrefix)), .. routes.Select(pk => new DynamoItemKey(pk, RoutePrefix))];
    }

    /// <summary>
    /// The tenant's <c>QR#</c> and <c>ROUTE#</c> keys from the TenantIndex (doc 07 §7.3 step 1: the purge deletes their
    /// files by key before the items).
    /// </summary>
    public async Task<IReadOnlyList<DynamoItemKey>> ListPublicRouteKeysForPurgeAsync(CancellationToken ct)
    {
        var keys = new List<DynamoItemKey>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = TableName,
                IndexName = DynamoKeys.TenantIndex,
                KeyConditionExpression = "#t = :t",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#t"] = DynamoKeys.TenantPk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":t"] = new(Root) },
                ExclusiveStartKey = start,
            }, ct).ConfigureAwait(false);
            keys.AddRange((page.Items ?? [])
                .Where(i => i[DynamoKeys.Pk].S.StartsWith(QrPrefix + "#", StringComparison.Ordinal) || i[DynamoKeys.Pk].S.StartsWith(RoutePrefix + "#", StringComparison.Ordinal))
                .Select(i => new DynamoItemKey(i[DynamoKeys.Pk].S, i[DynamoKeys.Sk].S)));
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        return keys;
    }

    public async Task<PublicRoute?> GetRouteAsync(string tenantSlug, string locationSlug, CancellationToken ct) =>
        await GetAsync(RouteKey(tenantSlug, locationSlug), ct).ConfigureAwait(false) is { } item && OwnedByTenant(item)
            ? new PublicRoute(Guid.Parse(item["locationId"].S, CultureInfo.InvariantCulture), tenantSlug, locationSlug, Long(item["revision"]))
            : null;

    public async Task<QrIdempotencyRecord?> GetQrIdempotencyAsync(Guid locationId, string key, CancellationToken ct) =>
        await GetAsync(QrIdempotencyKey(locationId, key), ct).ConfigureAwait(false) is { } item
            ? new QrIdempotencyRecord(item["code"].S, Guid.Parse(item["userId"].S, CultureInfo.InvariantCulture), item["requestHash"].S,
                DateTimeOffset.FromUnixTimeMilliseconds(Long(item["expiresAt"])))
            : null;

    // ---------------------------------------------------------------- writes

    /// <summary>
    /// The location's route item, if missing: created with its projection message in one transaction. A route that
    /// exists (any revision) is left alone. Slugs can't change yet (D6-20), so a route never moves.
    /// </summary>
    public async Task EnsureRouteAsync(Guid locationId, string tenantSlug, string locationSlug, DateTimeOffset now, CancellationToken ct)
    {
        var attributes = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new(RoutePrefix),
            ["locationId"] = new(locationId.ToString("D")),
            ["tenantSlug"] = new(tenantSlug),
            ["locationSlug"] = new(locationSlug),
            ["revision"] = Number(1),
            ["createdAt"] = Iso(now),
            [DynamoKeys.Gsi1Pk] = new(Root),
            [DynamoKeys.Gsi1Sk] = new($"{RoutePrefix}#{locationId:D}"),
        };
        AddProjectionWork(attributes, now);
        try
        {
            await writer.TransactAsync(
            [
                writer.Create(PublishingTable.Name, RouteKey(tenantSlug, locationSlug), attributes),
                Project(ProjectRoute, $"{tenantSlug}/{locationSlug}"),
            ], cancellationToken: ct).ConfigureAwait(false);
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 0))
        {
            // Already there.
        }
    }

    /// <summary>
    /// One transaction (P7, D6-20): the idempotency key (new, or expired), the new <c>QR#</c> item (<c>attribute_not_exists</c>)
    /// and its projection message. The code was reserved in the registry first.
    /// </summary>
    public async Task<QrCreateOutcome> CreateQrCodeAsync(QrCode code, string idempotencyKey, string requestHash, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(code);
        var attributes = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new(QrPrefix),
            ["tenantId"] = new(TenantId.ToString("D")),
            ["locationId"] = new(code.LocationId.ToString("D")),
            ["name"] = new(code.Name),
            ["status"] = new(QrCodes.Active),
            ["revision"] = Number(1),
            ["tenantSlug"] = new(code.TenantSlug),
            ["locationSlug"] = new(code.LocationSlug),
            ["createdAt"] = Iso(code.CreatedAt),
            ["createdBy"] = new(code.CreatedBy.ToString("D")),
            [DynamoKeys.Gsi1Pk] = new(Root),
            [DynamoKeys.Gsi1Sk] = new($"{QrPrefix}#{code.LocationId:D}#{code.Code}"),
        };
        AddProjectionWork(attributes, now);
        var expires = now + IdempotencyWindow;
        var record = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            ["entity"] = new(QrIdempotencyPrefix),
            ["code"] = new(code.Code),
            ["userId"] = new(code.CreatedBy.ToString("D")),
            ["requestHash"] = new(requestHash),
            ["expiresAt"] = Number(expires.ToUnixTimeMilliseconds()),
            ["ttl"] = Number((expires + TimeSpan.FromDays(1)).ToUnixTimeSeconds()),
        };
        try
        {
            await writer.TransactAsync(
            [
                writer.Upsert(PublishingTable.Name, QrIdempotencyKey(code.LocationId, idempotencyKey), record, IntentionalUpsert.IdempotencyKey,
                    new DynamoCondition(
                        "attribute_not_exists(#ipk) OR #iexp < :inow",
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["#ipk"] = DynamoKeys.Pk, ["#iexp"] = "expiresAt" },
                        new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":inow"] = Number(now.ToUnixTimeMilliseconds()) })),
                writer.Create(PublishingTable.Name, QrKey(code.Code), attributes),
                Project(ProjectQr, code.Code),
            ], cancellationToken: ct).ConfigureAwait(false);
            return QrCreateOutcome.Created;
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 0))
        {
            var existing = await GetQrIdempotencyAsync(code.LocationId, idempotencyKey, ct).ConfigureAwait(false);
            return existing is not null && existing.UserId == code.CreatedBy && existing.RequestHash == requestHash
                ? QrCreateOutcome.Replayed
                : QrCreateOutcome.KeyReused;
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 1))
        {
            return QrCreateOutcome.CodeTaken;
        }
    }

    /// <summary>
    /// Permanent revocation (D6-20): ACTIVE → REVOKED with the next revision and its projection message, in one
    /// transaction. False if the code wasn't ACTIVE any more (already revoked: the caller re-reads).
    /// </summary>
    public async Task<bool> TryRevokeQrCodeAsync(string code, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await writer.TransactAsync(
            [
                writer.Update(PublishingTable.Name, QrKey(code), ProjectionWork(new DynamoUpdate()
                        .Set("status", new(QrCodes.Revoked))
                        .Set("revokedAt", Iso(now))
                        .Set("revokedBy", new(userId.ToString("D")))
                        .Add("revision", Number(1)), now),
                    condition: new DynamoCondition(
                        "#st = :active",
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["#st"] = "status" },
                        new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":active"] = new(QrCodes.Active) })),
                Project(ProjectQr, code),
            ], cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 0))
        {
            return false;
        }
    }

    /// <summary>
    /// Puts an existing QR or route item back on the WorkIndex with a new projection message (rebuild, reconciler).
    /// Adds no revision. Not an upsert: a purged item stays purged. False if the item is gone.
    /// </summary>
    public async Task<bool> TryRequestProjectionAsync(DynamoItemKey key, DateTimeOffset now, CancellationToken ct)
    {
        var (kind, projectionKey) = ProjectionOf(key);
        try
        {
            await writer.TransactAsync(
            [
                writer.Update(PublishingTable.Name, key, ProjectionWork(new DynamoUpdate().Set("requeuedAt", Number(now.ToUnixTimeMilliseconds())), now)),
                Project(kind, projectionKey),
            ], cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        catch (TransactionCanceledException e) when (ConditionFailed(e, 0))
        {
            return false;
        }
    }

    /// <summary>
    /// After the file of <paramref name="revision"/> was written: off the WorkIndex, <c>projectedRevision</c> set, only if
    /// the item still has that revision (a newer change keeps its own pending entry). False if it changed or is gone.
    /// </summary>
    public async Task<bool> TryCompleteProjectionAsync(DynamoItemKey key, long revision, CancellationToken ct)
    {
        try
        {
            await writer.ExecuteAsync(writer.Update(PublishingTable.Name, key, new DynamoUpdate()
                    .Set("projectedRevision", Number(revision))
                    .Remove(DynamoKeys.Gsi2Pk)
                    .Remove(DynamoKeys.Gsi2Sk),
                condition: new DynamoCondition(
                    "#rev = :rev",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["#rev"] = "revision" },
                    new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":rev"] = Number(revision) })), ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>The raw item of a QR or route key for the projection (tenant checked); null if gone or another tenant's.</summary>
    public async Task<Dictionary<string, AttributeValue>?> GetPublicRouteItemAsync(DynamoItemKey key, CancellationToken ct) =>
        await GetAsync(key, ct).ConfigureAwait(false) is { } item && OwnedByTenant(item) ? item : null;

    public static QrCode ToQrCode(Dictionary<string, AttributeValue> a)
    {
        ArgumentNullException.ThrowIfNull(a);
        return new(
            a[DynamoKeys.Pk].S[(QrPrefix.Length + 1)..], Guid.Parse(a["locationId"].S, CultureInfo.InvariantCulture), a["name"].S, a["status"].S,
            Long(a["revision"]), OptionalLong(a, "projectedRevision"), a["tenantSlug"].S, a["locationSlug"].S,
            DateTimeOffset.Parse(a["createdAt"].S, CultureInfo.InvariantCulture), Guid.Parse(a["createdBy"].S, CultureInfo.InvariantCulture),
            a.TryGetValue("revokedAt", out var at) ? DateTimeOffset.Parse(at.S, CultureInfo.InvariantCulture) : null,
            a.TryGetValue("revokedBy", out var by) ? Guid.Parse(by.S, CultureInfo.InvariantCulture) : null);
    }

    /// <summary><c>qr</c>/code or <c>route</c>/<c>{tenantSlug}/{locationSlug}</c> of a QR or route key.</summary>
    public static (string Kind, string Key) ProjectionOf(DynamoItemKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var parts = key.Pk.Split('#');
        return parts switch
        {
            [QrPrefix, var code] => (ProjectQr, code),
            [RoutePrefix, var tenantSlug, var locationSlug] => (ProjectRoute, $"{tenantSlug}/{locationSlug}"),
            _ => throw new ArgumentException($"Not a QR or route key: {key.Pk}", nameof(key)),
        };
    }

    /// <summary>The item key a projection message refers to; null for a malformed message.</summary>
    public static DynamoItemKey? KeyOf(PublicRouteProjectMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Kind == ProjectQr && QrCodes.IsWellFormed(message.Key))
        {
            return QrKey(message.Key);
        }

        return message.Kind == ProjectRoute && message.Key.Split('/') is [var tenantSlug, var locationSlug]
            && IsSegment(tenantSlug) && IsSegment(locationSlug)
            ? RouteKey(tenantSlug, locationSlug)
            : null;
    }

    private static bool IsSegment(string value) =>
        value.Length is > 0 and <= 100 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private bool OwnedByTenant(Dictionary<string, AttributeValue> item) =>
        item.TryGetValue(DynamoKeys.TenantPk, out var owner) && owner.S == Root;

    private async Task<List<string>> QueryGsi1Async(string skPrefix, CancellationToken ct)
    {
        var keys = new List<string>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await dynamo.QueryAsync(new QueryRequest
            {
                TableName = TableName,
                IndexName = DynamoKeys.Gsi1Index,
                KeyConditionExpression = "#p = :p AND begins_with(#s, :s)",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#p"] = DynamoKeys.Gsi1Pk, ["#s"] = DynamoKeys.Gsi1Sk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":p"] = new(Root), [":s"] = new(skPrefix) },
                ExclusiveStartKey = start,
            }, ct).ConfigureAwait(false);
            keys.AddRange((page.Items ?? []).Select(i => i[DynamoKeys.Pk].S));
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        }
        while (start is not null);

        return keys;
    }

    private void AddProjectionWork(Dictionary<string, AttributeValue> attributes, DateTimeOffset now)
    {
        attributes[DynamoKeys.Gsi2Pk] = new(ProjectionWorkPartition);
        attributes[DynamoKeys.Gsi2Sk] = new(ProjectionWorkSortKey(now));
    }

    private DynamoUpdate ProjectionWork(DynamoUpdate update, DateTimeOffset now) => update
        .Set(DynamoKeys.Gsi2Pk, new(ProjectionWorkPartition))
        .Set(DynamoKeys.Gsi2Sk, new(ProjectionWorkSortKey(now)));

    private string ProjectionWorkSortKey(DateTimeOffset now) => $"{Iso(now).S}#{TenantId:D}";

    private DynamoWrite Project(string kind, string key) =>
        DynamoOutbox.Message(writer, PublishingTable.Name, new OutboundMessage(
            QueueNames.Publishing, MessagePublicRouteProject, TenantId, new PublicRouteProjectMessage(kind, key)));

    private DynamoItemKey QrIdempotencyKey(Guid locationId, string key) => new(LocationPartition(locationId), DynamoKeys.Key(QrIdempotencyPrefix, key));
}
