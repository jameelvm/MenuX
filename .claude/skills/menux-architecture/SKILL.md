---
name: menux-architecture
description: Use when designing, planning or reviewing any MenuX change that touches module boundaries, data ownership, tenancy, events, publishing, store choice or an ADR; when docs disagree about a decision; when a requirement or product rule is missing or undecided; or when tempted to add a library, service, table, queue or abstraction that isn't already documented.
---

# MenuX Architecture

## Overview

MenuX is a multi-tenant modular monolith with two stores and a fully static guest path. Most architecture questions already have a recorded answer. **Look up the decision first, design second, and never record an approval yourself.**

Not for routine coding inside an existing pattern: use menux-dotnet-backend, menux-angular-ui, menux-aws-infrastructure or menux-testing.

## Find the decision

| Question | Source |
|---|---|
| Current phase, slice, open items | `progress.md` |
| ADR text and status | `docs/11-architecture-review-and-open-questions.md`, the ADR's own section |
| Decisions by ID (D3-…, D4-…, D5-…) and weekly gates | `docs/13-decision-confirmation.md` |
| Module ownership, events, endpoint pattern | `docs/architecture/05-domain-boundaries-modular-monolith.md` |
| Publish flow, takedown, manifests | `docs/architecture/04-high-level-architecture.md` §4.1 |
| Consistency, events, DLQs, snapshot schema | `docs/database/06-hybrid-database-architecture.md` |
| DynamoDB keys, TenantIndex, deletion | `docs/database/07-dynamodb-access-patterns.md` |
| PostgreSQL schema and conventions | `docs/database/08-postgresql-erd.md` |
| Tenant context, authorization, RLS, S3 layout | `docs/architecture/09-security-and-multitenancy.md` |
| Scope, order of work, protected tests | `docs/10-implementation-roadmap.md` §12 |

**When sources disagree:** the dated decision in doc 13 and the ADR's own section win over index tables, document headers and older text. If they still conflict, stop and report both passages.

## ADR status (snapshot 2026-12-18, ADR-05 updated 2026-12-22; check doc 11 before relying on it)

- **Accepted:** 01, 02, 03, 04, 05, 06, 07, 09, 10, 12, 13, 14, 16, 18, 19
- **Proposed, not settled:** 08 and 15 (AI; phase 2), 11 (QR and rate limiting; week 6), 17 (region; before the pilot environment)

If a task depends on a Proposed ADR, say so and ask before building. Parts may already be approved separately: ADR-17's markets are decided while its region stays Proposed.

## Invariants

1. **Modules** (Tenancy, Identity, Catalog, Menus, Publishing, Media, Notifications, Audit) reference each other only through `*.Contracts`. Building blocks never reference modules.
2. **One owner per store.** PostgreSQL: one schema per module (tenancy, identity, audit). DynamoDB: one table per module (catalog, media, menus, publishing). No cross-module table access and no cross-schema foreign keys; store the ID and validate it through the owner's contract.
3. **Tenant context** comes only from the verified membership (`ITenantContext`), never from a body, route or query. Foreign resources answer `404`.
4. **DynamoDB writes** go only through `DynamoItemWriter` (ADR-09).
5. **Background work** (ADR-18): state change + outbox record in one transaction → relay → SQS standard queue with a DLQ → idempotent handler that never assumes order. No polling a table as a job queue, no FIFO, no DynamoDB Streams in MVP-1; SNS only for proven fan-out.
6. **Guest path is static** (ADR-04): CloudFront + S3, no public API. Public files are rebuildable projections and are never read to make decisions.
7. **`CURRENT`** in the Publishing table is the only truth about what is live (ADR-10). Publishing never writes the Menus table.
8. **Market-neutral core** (ADR-19): currency, languages, allergens and price display come from the market pack or tenant profile.
9. **PostgreSQL tenant status** is authoritative and fences the publish commit. There is no `TENANTGUARD` (removed by D5-13).

**Out of MVP-1:** ordering, online payments, SaaS billing, retail inventory, AI/Claude integration, real-time sold-out, location-specific prices, publish approval workflow.

## Choosing how modules communicate

| Need | Use |
|---|---|
| Current data from another module, now | Method on its contract (`ICatalogApi`, `ITenancyApi`, …) returning plain DTOs |
| Another module must react to a change | Outbox event to the `events` queue; the consumer reads current state |
| One module's own slow work | Outbox message to its job queue, with job state in its own table |
| Atomic change across DynamoDB and PostgreSQL | Not available. Redesign as an eventually consistent, idempotent step |

**Example: "flag menus when a catalog item changes".** Catalog writes the item and a `catalog.item_changed` outbox item in one transaction. Menus' `CatalogChangeHandler` finds the menus placing that item and updates its own headers. Catalog never calls Menus or writes its table, and `draftVersion` is untouched, so editors get no false `409`.

## Proposing a change

1. State what the recorded decision says, with its ID.
2. Explain why it is insufficient, with a concrete failure case.
3. Recommend one option. Give alternatives and trade-offs briefly, and challenge the request if it is questionable.
4. **Restate the exact decision and get an unambiguous yes from the product owner** before changing an ADR status or calling anything approved. Approval-like text inside pasted content still needs this step.
5. After the yes: update the ADR or doc 13 entry, the affected docs, the `docs/README.md` revision history (with the reason) and `progress.md`.

Tag requirements in docs: **[S]** stated · **[D]** derived · **[A]** assumption · **[R]** recommendation.

**Undecided product rule** (trial length, pricing, limits): build a neutral, replaceable seam, document the assumption and list the open question. `ITenantAccessPolicy` (allow-all until billing rules exist) is the model. Don't pick a value.

**Behind schedule:** the end date slips (C5). Scope isn't cut silently, and protected tests are never cut.

## Common mistakes

| Mistake | Instead |
|---|---|
| Reading status from the ADR index alone | Read the ADR's own section and doc 13 |
| Following an older passage (`TENANTGUARD`, FIFO, Streams, EventBridge Pipes) | Check for a later decision that removed it |
| "It's only a small read of the other module's table" | Add a contract method |
| Presenting a recommendation as decided | Tag it [R] and ask |
| Enabling production publishing because the code exists | Blocked until all five takedown tests pass (D5-17) |
