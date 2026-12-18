---
name: menux-testing
description: Use when adding, changing, running or debugging MenuX tests, when finishing a feature or bug fix, when a cross-tenant harness, TenantIndex coverage scan, OpenAPI snapshot or architecture test fails, when tests are flaky or pass locally but fail in CI, or when time pressure suggests skipping or weakening a test.
---

# MenuX Testing

## Overview

Tests run production code against real engines in containers. **Protected tests (doc 10 §12.2) are never removed, skipped, weakened or postponed to save time. If work runs late, the end date slips.**

## Which test to write

| Change | Test |
|---|---|
| Pure rule (validation, ranking, snapshot, form mapping) | Unit test, no host |
| Endpoint | API test with `ApiFactory`, plus cross-tenant harness samples |
| DynamoDB write or condition | Integration test, including the losing side of a race |
| Message or handler | `WorkerHarness`: duplicate, out-of-order, inactive tenant, crash and retry |
| New table or purge | Tenant deletion test with a second tenant left intact |
| New module or project | Update the lists in `ArchitectureTests/Modules.cs` |
| Menu-changing route | Add it to `MenuChangeRoutes` (drives the location-scope and `changeSeq` tests) |
| Angular API service | `HttpTestingController` spec: URL, method, body, error mapping |
| UI text | Spec for keys built at run time |

Backend tests live in `src/backend/tests`, frontend specs beside their source. The root `tests/` folder is empty.

## Commands

From `src/backend` (integration tests need Docker running):

```bash
dotnet test --solution MenuX.slnx
dotnet test --project tests/MenuX.ArchitectureTests/MenuX.ArchitectureTests.csproj
dotnet test --project tests/MenuX.IntegrationTests/MenuX.IntegrationTests.csproj --filter-class "*PublishWorkerTests"
```

From `src/frontend`:

```bash
npx ng test admin --watch=false
npx ng test admin --watch=false --include "**/locations.spec.ts"
```

Use filters while working; run the full affected suite before reporting done.

## Integration test building blocks

- Fixtures start PostgreSQL, DynamoDB Local, LocalStack and Keycloak with Testcontainers and use the production migrations and table definitions. Compose isn't needed.
- `ApiFactory.SignInAsync` gives an `ApiClient` with anti-forgery handling. Only authentication is replaced; `BffLoginTests` covers the real login.
- `WorkerHarness` runs the real worker composition **without** background services, so the test drives each step.
- Anything using the worker belongs to `[Collection(WorkerTestGroup.Name)]`.

```csharp
[Collection(WorkerTestGroup.Name)]
public sealed class CatalogChangeEventsTests(PostgresFixture db, LocalStackFixture localStack) : IDisposable
{
    private readonly ApiFactory _api = new(db);

    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task An_item_edit_flags_the_menu_that_places_it()
    {
        await using var worker = await WorkerHarness.CreateAsync(db, localStack);
        using var editor = await _api.SignInAsync("item-edit");
        var tenant = await editor.CreateTenantAsync();   // own tenant, own data
        var item = await editor.CreateCatalogItemAsync(tenant);
        // … place the item on a menu, clear its flag, edit the item …

        await worker.RelayDynamoAsync();                 // DynamoDB outbox → SQS
        await worker.DrainAsync(QueueNames.Events);      // run the handlers now

        // … assert this tenant's menu header: flag true, draftVersion unchanged
    }
}
```

## Rules

1. **Isolate by tenant.** Create a new tenant per test and assert only its rows, items and messages. Queues and outboxes are shared, so never assert global queue or relay counts. Use `RelayUntilSentAsync(tenant)` for the PostgreSQL outbox and `ContainsAsync` for one message.
2. **Control steps, not time.** Drive relay, poll and worker by hand, or use the existing observers, `TestClock` and fault proxies (see `PublishingTestHost.cs` and `FaultyDynamo.cs`). No `Task.Delay` to win a race.
3. **Test refusals fully:** status code, error `code`, and no side effects (no version increment, data change, audit entry or outbox record).
4. **Use real engines** for persistence and messaging. Wrap a real client to inject faults instead of mocking it.
5. **Check that the test can fail.** For guards and races, remove the condition temporarily, see the test fail, then restore it.
6. **Name tests as sentences** in snake_case, and state the protected group and decision ID in the class summary.
7. Pass `TestContext.Current.CancellationToken`.
8. Use synthetic data only (`@example.test`).

**Emulator limits:** DynamoDB Local updates GSIs immediately, so simulate index lag where it matters. A green LocalStack test doesn't prove AWS behaviour; AWS-only checks are marked "pending AWS" (doc 10 §12.7).

## Protected groups (full text: doc 10 §12.2)

1. Cross-tenant isolation for every endpoint; RLS
2. TenantIndex coverage scan; writer-only architecture rule
3. Tenant deletion end to end
4. Publish consistency, races and SQS redelivery
5. Recovery: projection rebuild, restore drills
6. Optimistic concurrency on menu and header edits
7. Catalog change events
8. Tenant-status fencing, suspension takedown, location scope, manifest builds

Takedown tests (2) and (4) belong to slice 5d. No production publishing until all five takedown tests pass.

## When a guard test fails

| Failure | Do | Don't |
|---|---|---|
| `no cross-tenant sample for …` | Add a tenant A resource to `samples`, and a valid body or header | Add the route to `TenantFree` unless it truly needs no tenant |
| Harness got 400 instead of 404 | Make the sample body valid, then check the endpoint's order | Accept 400 |
| Coverage scan: items without tenant tags | Fix the write path | Extend the allow-list |
| Writer rule violation | Use `DynamoItemWriter` | Exempt the class |
| `openapi.v1.json is out of date` | Regenerate (below) and review the diff | Edit the JSON by hand |
| Shared-queue test fails only in CI | Scope assertions to your tenant or message | Add retries or sleeps |

```bash
# Bash, from src/backend
MENUX_UPDATE_OPENAPI=1 dotnet test --project tests/MenuX.IntegrationTests/MenuX.IntegrationTests.csproj --filter-class "*OpenApiDocumentTests"
```

In PowerShell, set `$env:MENUX_UPDATE_OPENAPI = '1'` first and remove it afterwards.

## Reporting

State what ran and the counts. Name anything skipped or not run (for example, Docker unavailable) and any failure with its output. A filtered run isn't a full pass.

| Excuse | Reality |
|---|---|
| "The race is unlikely" | Protected tests exist for unlikely races |
| "We'll add the isolation test later" | It is part of the endpoint's Definition of Done |
| "The test is flaky, skip it" | Find the shared state or timing dependency |
| "The deadline is close" | Decision C5: the date moves, the tests stay |
