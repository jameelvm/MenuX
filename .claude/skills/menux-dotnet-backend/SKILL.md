---
name: menux-dotnet-backend
description: Use when writing, changing or reviewing C# under src/backend, including Minimal API endpoints, module services, contracts, DynamoDB stores, EF Core or SQL migrations, outbox messages, SQS handlers, the worker, tenant purges and package versions, or when hitting DynamoKeyException, TransactionCanceledException, "transaction required" or migration checksum errors.
---

# MenuX .NET Backend

## Overview

.NET 10 modular monolith with hosts `Host.Api`, `Host.Worker` and `Host.Migrator`. **Endpoints do HTTP, services hold workflows, stores own persistence, and every write is tenant-scoped and concurrency-checked.**

For boundaries and undecided rules use menux-architecture; for test patterns, menux-testing.

## Module layout

`src/Modules/<Name>/MenuX.<Name>.Contracts` holds the public interface, DTOs and events, with no package references (permission keys: `Permissions` in Identity.Contracts). `MenuX.<Name>` holds the internals:

| Folder | Holds |
|---|---|
| `Endpoints/` | Routes, request binding, response mapping |
| `Application/` | Services, requests, validation, result types, message handlers |
| `Domain/` | Models and pure rules |
| `Infrastructure/` | Stores, table definition, DbContext, SQL migrations |
| `<Name>Module.cs` | `Add<Name>Module` (both hosts), `Add<Name>Worker` (worker only) |

## Adding an endpoint

1. Map it in the module's `Map…Endpoints` group with Minimal APIs, not controllers.
2. Add `.RequireTenant()` for reads or `.RequirePermission(Permissions.X)` for writes. Check permissions, never role names.
3. Add `.WithName`, `.WithSummary`, `.Produces<T>()` and the problem responses; they feed the OpenAPI document.
4. Put the workflow in a service that returns the module's result type (`CatalogResult<T>`, `MenuResult<T>`), free of HTTP types.
5. Add cross-tenant samples and regenerate OpenAPI (menux-testing).

```csharp
catalog.MapPut("/items/{itemId:guid}", ReplaceAsync).RequirePermission(Permissions.CatalogEdit)
    .WithName("ReplaceCatalogItem").WithSummary("Replace an item's content (send the version you loaded)")
    .Produces<ItemResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);

private static async Task<IResult> ReplaceAsync(
    Guid itemId, ItemRequest request, CatalogItemService items, CancellationToken ct) =>
    CatalogEndpoints.ToHttp(await items.ReplaceAsync(itemId, request, ct), ItemResponse.From);
```

The `/api` group already handles authentication, anti-forgery, the tenant-status gate and committing the PostgreSQL transaction when the status is below 400.

**Status codes:** foreign or unknown resource `404` · missing permission or location scope `403` · validation `400` · stale version `409` with `code: "version_conflict"` and `currentVersion`.

**Menu changes** check in the order 404 → 403 → 400 → 409, with no side effects on refusal. Use `tenant.CanAccessAllLocations(...)`: an empty set means tenant-wide, which location-limited members may not change (D5-8). `POST /publish` has its own precedence (D5-18, doc 04 §4.1).

## Tenant context

Inject `ITenantContext`; never accept a tenant ID from a payload. An architecture test limits who may use `ITenantContextSetter`. Platform sweeps use `PlatformTenantScope.Create` with IDs from the tenant registry.

## DynamoDB

Reads use the SDK directly. **Every write goes through `DynamoItemWriter`**, which sets `TENANT_PK`/`TENANT_SK` and the existence condition.

```csharp
// State change and its event commit together or not at all (ADR-18).
public Task ReplaceItemAsync(CatalogItem item, string defaultLanguage, long expectedVersion, CatalogChange change, CancellationToken ct) =>
    writer.TransactAsync(
        [writer.Replace(CatalogTable.Name, ItemKey(item.Id), ItemAttributes(item, defaultLanguage), expectedVersion), Event(change)],
        cancellationToken: ct);

private DynamoWrite Event(CatalogChange change) =>
    DynamoOutbox.Message(writer, CatalogTable.Name, new OutboundMessage(QueueNames.Events, change.Type, TenantId, change.Payload));
```

| Operation | Use |
|---|---|
| New item | `Create` |
| Full change with a version check | `Replace`, or `Update(..., expectedVersion)` |
| Guarded state transition | `Update` with a `DynamoCondition` |
| Upsert | Only an existing `IntentionalUpsert` value; a new one needs a decision |

- Build keys with `DynamoKeys.Key("ITEM", id)`. Segments are `[A-Za-z0-9_-]`; no user text in table keys. New IDs are `Guid.CreateVersion7()`.
- Design from an access pattern in doc 07, and add it there if new. Use `Query` or `GetItem`, never `Scan`. Set `ConsistentRead` when an editor must see their own save or a decision depends on it. GSIs are eventually consistent.
- A failed condition throws `ConditionalCheckFailedException` from `ExecuteAsync` and `TransactionCanceledException` from `TransactAsync`.
- In menu edits, only a changed `META` version is a `409`. Retry `TransactionConflict` with a fresh read (at most 3 attempts), then return `503` (D5-16).
- Never pass a stored counter back through `Set`; use `Add`, or concurrent increments are lost.

## PostgreSQL

- Module contexts derive from `TenantScopedDbContext` and share `PostgresUnitOfWork`: one transaction per request, so `SET LOCAL app.tenant_id` and RLS apply. Where a context isn't already on that transaction, read through `InTenantTransactionAsync`.
- Migrations are SQL-first: `Infrastructure/Migrations/NNNN_<module>_<what>.sql`. **Never edit an applied script**, not even a comment; the runner checks checksums. Add a new one.
- A new tenant table needs `tenant_id uuid NOT NULL`, composite `(tenant_id, id)` foreign keys within the schema, `ENABLE` **and** `FORCE ROW LEVEL SECURITY`, a `tenant_isolation` policy with `USING` and `WITH CHECK`, and minimal grants.
- Money is `bigint` minor units plus currency; time is `timestamptz` in UTC; status is `text` + `CHECK`.

## Messages and handlers

Payloads carry identifiers and versions only. PostgreSQL modules write through `IOutbox.EnqueueAsync`, DynamoDB modules through `DynamoOutbox.Message` (the table needs `HasOutbox: true`).

A handler must:

- load current state and act only if the work is still needed;
- give the same safe result for duplicate, late and out-of-order messages, through a conditional update or an inbox schema;
- be registered in `Add<Name>Worker`. The default drops messages for non-active tenants; choose `TenantRequirement.AnyStatus` only if the handler checks the status itself;
- throw on failure so SQS retries, never swallow an error and acknowledge it.

**Publishing:** every job write after the claim is conditional on `leaseToken`. Commit only through `TenantFencedCommit`, with only the DynamoDB call inside the fence. `CommittedLockLost` means committed, so request a status re-check; it never means failed. Don't write a public manifest outside the fenced builder (D5-9, D5-17). Read doc 04 §4.1 before any change here.

## Other rules

- Warnings are errors. Use `ArgumentNullException.ThrowIfNull`, `ConfigureAwait(false)` in library code, a `CancellationToken` on async calls, `sealed` classes and primary constructors, as in nearby code.
- Log with `[LoggerMessage]` and identifiers only: never names, emails, tokens or bodies.
- Record security-relevant changes with `IAuditLog.RecordAsync`.
- Market rules come from the tenant profile and `MarketPacks`.
- Package versions live only in `Directory.Packages.props`. For a new package, check `docs/architecture/library-licences.md` and record the version in `versions.md`.
- A module that stores tenant data registers a purge (`AddDynamoTenantPurge` or `ITenantDataPurge`). Purges delete S3 versions too, and write no outbox records.

## Commands (from `src/backend`)

```bash
dotnet build MenuX.slnx
dotnet test --project tests/MenuX.ArchitectureTests/MenuX.ArchitectureTests.csproj
dotnet test --solution MenuX.slnx      # integration tests need Docker
```

## Common mistakes

| Mistake | Instead |
|---|---|
| `dynamo.PutItemAsync` in a store | `DynamoItemWriter`; an architecture test fails otherwise |
| Saving, then sending to SQS | Outbox record in the same transaction |
| Mapping every `TransactionCanceledException` to `409` | Inspect the reasons or re-read the version |
| Referencing another module's internals | Extend its contract |
| Assuming a message arrives once or in order | Conditional, idempotent handling |
