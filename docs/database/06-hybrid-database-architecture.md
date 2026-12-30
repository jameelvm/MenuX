# 06 — Hybrid Database Architecture

Tags: [S] stated · [D] derived · [A] assumption · [R] recommendation
**Revision 0.3 (DRAFT, pending approval — doc 13):** media table (X-1); outbox without Streams, relayed to Amazon SQS (§5, ADR-18, accepted 2026-11-21); manifest TTL 30 s and snapshot retention (§6); retention per U13 (provisional); deletion lifecycle (§9).
Revision 0.2: hybrid design **accepted** (§1, §2.5); authoritative state vs. projections (§3, §4, §6); tenant data lifecycle (§9); local development (§8).

---

## 1. Decision [S] — **Accepted** (ADR-03, Rev 0.2)
- **DynamoDB** for menu and catalogue domains.
- **PostgreSQL** for orders and financial transactions.

## 2. Review of the decision (Rev 0.1 analysis, kept for context)

### 2.1 What the hybrid design does well
| Benefit | Detail |
|---------|--------|
| Catalogue scales with no capacity planning | On-demand DynamoDB, per-request billing, near-zero idle cost. |
| ACID money handling | Orders, payments, refunds and ledgers need multi-row transactions, constraints and ad-hoc reporting. PostgreSQL is the right tool. |
| Matches access patterns | Menus are read and written as whole aggregates ("load this menu"). That suits a key-value/document model. |

### 2.2 What it costs
| Cost | Detail |
|------|--------|
| Two persistence technologies | Two sets of tests, local dev setups, backup/restore runbooks, monitoring, migration tooling. |
| No cross-store transactions | Anything spanning both needs outbox/eventual consistency (e.g., tenant deletion). |
| DynamoDB requires knowing access patterns up front | New admin features (search, filter, "items without images", reporting) often need new GSIs or a search index. The admin portal is exactly where those requests appear. |
| Reporting | Catalogue analytics need export (DynamoDB → S3 export → Athena). |
| Team skills | Single-table DynamoDB design is a specialist skill. Mistakes are expensive to fix later. |

### 2.3 The key observation
**The highest-volume read path (customers viewing menus) should not hit DynamoDB at all.** It is served from S3/CloudFront snapshots (doc 04). DynamoDB's main strength, predictable latency at massive read scale, therefore applies mainly to **admin traffic, which is low**. The menu domain's actual workload (moderate writes, hierarchical documents, admin filtering) is something PostgreSQL with `jsonb` handles easily.

### 2.4 Options considered (Rev 0.1)

| Option | Description | When it's right |
|--------|-------------|-----------------|
| **A. Hybrid as stated** | DynamoDB (catalog/menus/publishing) + PostgreSQL (tenancy, billing, orders, payments) | Ordering + payments confirmed **and** team has DynamoDB experience **and** there's a strategic reason (e.g., very large catalogue scale, future multi-region active-active via Global Tables). |
| **B. PostgreSQL only** | All modules in PostgreSQL (separate schemas). Menus as relational tables plus `jsonb` for translations/overrides. S3+CDN snapshots for public reads. | Small team, fast delivery, heavy admin querying. |
| **C. DynamoDB only** | Including orders. | **Not recommended.** Financial records need constraints, transactions across many rows, and reporting. |

### 2.5 Decision (Rev 0.2): Option A accepted
Architecture Review 0.2 accepted the hybrid design. DynamoDB holds Catalog, Menu Authoring and Publishing metadata; PostgreSQL holds the relational and transactional domains. The costs in §2.2 are accepted and mitigated by:
- access patterns specified before implementation (doc 07);
- a `TenantIndex` GSI on every table, so all of a tenant's data can be enumerated (doc 07 §7);
- a single authoritative publication record, with S3 files as rebuildable projections (§6; doc 04 §4.1);
- a transactional outbox in both stores for cross-store consistency (§5);
- DynamoDB export to S3 + Athena for reporting;
- persistence hidden behind each module's repositories, so a module's store can still change later if ever needed.

## 3. Data placement (Option A)

| Data | Store | Reason |
|------|-------|--------|
| Tenants, locations, settings | PostgreSQL `tenancy` | Relational, referenced by orders and billing; low volume; needs constraints (unique slugs). |
| Users, memberships, roles | PostgreSQL `identity` | Relational many-to-many; permission checks. Credentials live in Cognito. |
| Subscriptions, plans, entitlements | PostgreSQL `billing` | Financial. |
| Catalogue items, modifiers, allergens, translations | DynamoDB `catalog` | Stated. |
| Menus, sections, placements, schedules, availability | DynamoDB `menus` | Stated. |
| Publication pointer (**authoritative**), publish jobs, published versions, routes, QR codes | DynamoDB `publishing` (authoritative) + S3 projections | Key-value lookups; one transactional source of truth; immutable blobs. |
| Media metadata, upload sessions | DynamoDB `media` table (Rev 0.3, X-1) | Owned by the Media module; key-value by asset ID. |
| AI jobs & suggestions (phase 2) | DynamoDB `ai` table with TTL | Short-lived documents; TTL auto-expiry. |
| AI usage ledger (phase 2) | PostgreSQL `ai` schema | Cost reporting, aggregations. |
| Orders, order lines, payments, refunds, ledger | PostgreSQL `ordering`, `payments` | Stated; ACID. **Out of MVP-1** (ADR-12); design retained. |
| Tenant deletion jobs and per-module progress | PostgreSQL `tenancy` | Orchestration state for §9. |
| Audit events | PostgreSQL `audit` (monthly partitions) → archived to S3 | Queryable by tenant/time; append-only. |
| Outbox | PostgreSQL `<schema>.outbox` tables; DynamoDB `OUTBOX` items in each module table (no Streams in MVP-1) | See §5. |
| Background jobs | Amazon SQS standard queues + DLQs; authoritative job state stays in DynamoDB items / PostgreSQL rows | Enqueued via the outbox relay (ADR-18). |
| Scan analytics (phase 2) | S3 (CloudFront standard logs) + Athena | No OLTP load. |

Retention for active and deleted tenants: doc 08 §6 (U13, provisional pending legal review).

## 4. Consistency model

| Interaction | Consistency | Mechanism |
|-------------|-------------|-----------|
| Within one menu (sections + placements) | Strong for the writer | Single partition; conditional writes with `version` attribute; `TransactWriteItems` for multi-item changes (≤ 100 items). |
| Draft → live menu | Eventual (seconds) | Publish job state machine. The authoritative pointer is committed in one transaction; projections are rebuilt idempotently (doc 04 §4.1). |
| Authoritative pointer → public files | Eventual (≤ ~30 s after LIVE, by TTL) | Per-location `MANIFEST` dirty state rebuilt under a lease; reconciler every 5 min. Customers always see a complete earlier or later version, never a mix. |
| Catalog item edit → menus that use it | Eventual | `ItemChanged`/`ItemArchived`/`ModifierGroupChanged` outbox item (same transaction as the item or group write; F3 approved 2026-12-06) → relay → SQS `events` → handler → menus flagged "unpublished changes". **Published menus never change implicitly.** A change becomes visible only after a republish. |
| Order ↔ menu | Snapshot | Order line copies name, price, modifiers, tax category from the **published version** the guest saw; server re-validates the price against that version. |
| Tenant lifecycle ↔ catalogue | Eventual | `TenantSuspended`/`TenantDeletionScheduled` events via the PostgreSQL outbox → relay → SQS `events` → handlers in each module; deletion via per-module job rows (doc 07 §7.3). |

## 5. Event propagation and background work (Rev 0.3, ADR-18)

```mermaid
flowchart LR
  subgraph PG[PostgreSQL module]
    T1[business rows] --- O1[(schema.outbox)]
    J1[(job rows e.g. deletion modules)]
  end
  subgraph DDB[DynamoDB module table]
    T2[business items] --- O2[(OUTBOX items)]
    W2[(job state: jobs, MANIFEST, media, projections)]
    WI{{sparse WorkIndex: unsent outbox}}
    O2 --> WI
    W2 --> WI
  end
  WRK[Worker: outbox relay, SQS consumers, leases]
  O1 --> WRK
  J1 --> WRK
  WI --> WRK
  WRK --> H[in-process handlers, idempotent via inbox]
```

- **PostgreSQL modules:** business rows and an `<schema>.outbox` row in one transaction. The relay reads `published_at IS NULL`, sends to SQS, then sets `published_at`. Job rows (e.g. deletion modules) are claimed by the handler that receives their message, with a conditional status update plus a lease (duplicate guard).
- **DynamoDB modules:** business items and an `OUTBOX` item (`T#{t}#OUTBOX / EVT#{ulid}`) in one `TransactWriteItems`. Unsent outbox items carry WorkIndex attributes until the relay has sent them. Job items are claimed by the receiving handler with a conditional update and a lease.
- **Dispatch (ADR-18):** the relay sends outbox records to SQS (`publishing`, `media`, `tenancy`, `events`, `notifications` queues, each with a DLQ). Delivery is at least once and unordered. Handlers are idempotent via an inbox (`<schema>.inbox`, or DynamoDB `INBOX#` items with TTL, tagged with `TENANT_*`). Handlers skip events for non-active tenants.
- **Retries and failures:** a message is deleted only after success; otherwise it reappears after the visibility timeout with increasing back-off, and moves to the DLQ after 5 failed receives (14-day retention; alerting, inspection and redrive in §5.1). A reconciler re-enqueues jobs whose state stops progressing.
- **No DynamoDB Streams in MVP-1** (purge deletes write no outbox records, so they trigger nothing downstream). **SNS later**, only when an event needs several independent subscribers.

### 5.1 SQS dead-letter queues: alerting, inspection and redrive (ADR-18)

Settings (product owner, 2026-11-21): every queue (`publishing`, `media`, `tenancy`, `events`, `notifications`) has its own DLQ; a message moves to the DLQ after **5 failed receives** (`maxReceiveCount = 5`); DLQ messages are kept for **14 days** (`MessageRetentionPeriod = 1209600`). The main queue's retention is longer than the time the reconciler needs to notice stalled work.

**Alerting**
- CloudWatch alarm per DLQ: `ApproximateNumberOfMessagesVisible > 0` for 5 minutes → notification (same channel as the budget alert until an on-call channel exists).
- CloudWatch alarm per main queue: `ApproximateAgeOfOldestMessage` above the queue's expected processing time (initial value 15 minutes) → notification.
- Outbox relay backlog (unsent outbox records older than 5 minutes) → alarm; this catches a stuck relay, which SQS metrics can't see.
- Locally, the same checks run as integration-test assertions; there is no alarming in LocalStack.

**Inspection (read-only first)**
1. Identify the queue and the time window from the alarm.
2. Peek at messages without deleting them: `aws sqs receive-message --queue-url <dlq-url> --max-number-of-messages 10 --visibility-timeout 30 --attribute-names All --message-attribute-names All`. Messages carry identifiers only (tenant, entity, job, version), never content, so they are safe to view.
3. Use `ApproximateReceiveCount`, `SentTimestamp` and the identifiers to find the handler's structured logs and traces (correlation ID = outbox event ID).
4. Check the authoritative state (job item, `MANIFEST`, asset, deletion module row). If the work has since completed through another path, or the tenant is no longer active, the message is obsolete.
5. Record the cause (code defect, bad data, dependency outage, tenant state) in the incident log.

**Redrive (after the cause is fixed)**
1. Deploy the fix, or confirm the dependency has recovered.
2. Redrive with SQS's built-in DLQ redrive back to the source queue: `aws sqs start-message-move-task --source-arn <dlq-arn>` (optionally `--max-number-of-messages-per-second`), and watch it with `aws sqs list-message-move-tasks --source-arn <dlq-arn>`.
3. Handlers are idempotent and re-check the current state, so redriven duplicates or obsolete messages do no harm.
4. Messages that must not be retried (for example for a deleted tenant) are deleted from the DLQ deliberately after step 4 of the inspection, and that decision is logged.
5. Confirm the DLQ depth returns to 0 and the affected jobs reach their final state; close the alarm.

**Never:** purge a DLQ without inspection; edit message bodies; redrive before the cause is understood.

## 6. Public read model (store-independent)

**Principle (Rev 0.2; corrected by D6-16, 2026-12-21): DynamoDB holds the authoritative state. Every public S3 file except the published snapshots is a derived projection** that can be deleted and rebuilt from it (worker command `rebuild-public-files`, D6-17), and public files are never read to make write decisions. **Snapshots are stored content, not projections:** each holds the content of one published version, which exists only there. The database records its key and SHA-256 checksum (`VER#`, `CURRENT`) but can't recreate it, because the draft has moved on. Snapshots are protected by bucket versioning and checked by the reconciler (alarm when a live one is missing, the menu stays listed); a lost one is restored from an earlier S3 version with the same checksum (`restore-snapshots`) or the menu is republished. The authoritative publication pointer and publish failure handling are described in doc 04 §4.1 and doc 07 §3.3.

```
s3://ms-{env}-public-data/        (served by CloudFront under /data/)
  data/t/{tenantId}/snapshots/{sha256}.json                   # immutable, content-addressed menu snapshot; long cache
  data/t/{tenantId}/locations/{locationId}/manifest.json      # projection: live menus, schedules, snapshot URLs, tenant status, builtVersion; Cache-Control max-age=30 (invalidated only on suspension/deletion)
  data/t/{tenantId}/locations/{locationId}/availability.json  # sold-out overlay; ~10 s TTL  [A]
  data/qr/{code}.json                                         # projection of the QR item: status, tenantId, locationId, slugs, manifest path; revoked: only {"status":"revoked"}; max-age=300
  data/routes/{tenantSlug}/{locationSlug}.json                # projection of the ROUTE item: tenantId, locationId, slugs, manifest path (or redirect after a slug rename); max-age=300
```
- **QR and route files (slice 6e, D6-20):** written by the worker from the `QR#`/`ROUTE#` items, never read back; an older write can't overwrite a newer one (revision check, doc 07 P7). A suspension leaves them unchanged (the manifest they point to is taken down); a deactivated location keeps them; a business purge deletes every version of each by key. No print files are stored: SVG and PNG are generated on request.
- Snapshot JSON is fully denormalized: sections, items, resolved overrides, image renditions, allergens, all languages. Schema v1: §6.1.
- Size limit (D5-18): 500 KB of serialized content; a larger snapshot fails the publish job (`snapshot_too_large`), never truncated. Splitting per language is not built.
- **Why tenantId, not slug, in the data paths:** slugs can change; IDs don't. Public URLs use slugs, which are resolved through the route projection files.
- QR and route files are outside the tenant prefix because they're looked up by code or slug. Tenant deletion removes them by an explicit key list (doc 07 §7.3).
- Snapshot retention: D5-5 (doc 13 §1h, doc 04 §4.1): keep the version in `CURRENT`, the latest 10 versions and every version under 12 months; cleanup deletes only unreferenced snapshot objects after a 7-day grace period. Built in slice 8e-7; a Super Admin sets the age (D8-10).

### 6.1 Snapshot schema v1 (slice 5c; D5-18, approved 2026-12-17)

**Hash and storage [D].** The snapshot is the menu's **content only**. Serialization is deterministic: object keys sorted ordinally, arrays in display order, numbers as integers (prices in minor units), no insignificant whitespace, UTF-8, culture-invariant. `hash = SHA-256` (lowercase hex) of those bytes; key `data/t/{tenantId}/snapshots/{hash}.json` in the public-data bucket, written with `If-None-Match: *` (`412` = already stored = success), `Content-Type: application/json`, `Cache-Control: max-age=31536000, immutable`. Same draft and catalog state → same bytes → same key. Size limit 500 KB of serialized content → otherwise FAILED `snapshot_too_large` (never truncated).

**Not in the snapshot:** `publishNumber`, timestamps, job ID (they would change the hash and make UNCHANGED impossible); **locations and schedule** (held in `CURRENT` / `VER#` and compared separately, D5-10); anything in the right-hand column of the table below marked *manifest*.

```
{
  "schemaVersion": 1,
  "menuId": "…",
  "name": { "en-US": "…", "ar-AE": "…" },          // every language present on the draft
  "description": { … },
  "sections": [                                       // visible sections, rank order
    { "id": "…", "name": { … }, "description": { … },
      "items": [                                      // visible placements, rank order
        { "id": "<catalog item id>",
          "name": { … }, "description": { … },
          "price": { "amount": 1250, "currency": "USD" } | null,   // menu override if set, else catalog base price
          "priceOverridden": true | false,
          "variants": [ { "id": "…", "name": { … }, "price": { … }, "calories": 650 | null } ],
          "modifierGroups": [ { "id": "…", "name": { … }, "minSelections": 0, "maxSelections": 1,
                                "options": [ { "id": "…", "name": { … }, "priceDelta": { … } } ] } ],
          "allergens": [ "milk", … ],                 // canonical codes, sorted
          "dietary": [ … ],                           // codes, sorted
          "containsPork": true | false | null, "containsAlcohol": … , "halalStatus": "…" | null,
          "calories": 650 | null,
          "soldOut": true | false,
          "image": { "assetId": "…", "renditions": [ { "width": 320, "height": 240, "key": "t/{t}/processed/{asset}/320.webp" } ] } | null
        } ] } ],
  "design": {                                         // optional (MB-6); absent = the standard MenuX look
    "template": "classic-heritage", "version": 1, "kind": "classic" | "visual",
    "options": { "palette": "burgundy", "ornament": "olive", "price": "plain" },
    "colors": { "background": "#fbf3e6", … }          // the palette's final values; designs with dark areas also have header, panel, onDark
  }
}
```

**Fonts (2026-12-27, doc 13 §1l):** `design.typography` = `{key, own, version}` names the approved font combination (`own`: the fonts of the design's stylesheet, no further file). Left out when the menu has none, so designs published before keep their bytes and hash (pinned by a test); guests then see the design's own fonts.

**Design (2026-12-27, doc 13 §1l MB-6):** `design` is left out completely when a menu has none, so the bytes and the hash of every menu without a design are the same as before (pinned by a test). `schemaVersion` stays 1: a guest app that doesn't know the field or the template shows the standard look.

**Where every guest-visible input is represented (closes the D5-16 open point):**

| Guest-visible input | Represented in | Change signal (what makes the menu show it) |
|---|---|---|
| Menu name, description, sections, order, hidden sections/items | Snapshot | Draft edit → `changeSeq` (5b) → republish |
| Item text, variants, modifier groups, allergens, dietary, pork/alcohol/halal, calories | Snapshot (copied from the catalog at build time) | F3 catalog events → `changeSeq` → republish |
| **Currency** | Snapshot: every price carries its own `currency` (catalog prices, variants, modifier deltas and overrides; U10 price object). The tenant's default currency only fills in a missing currency at input time; changing it later does not change stored prices | Item or override edit → tracked |
| Design | Snapshot (`design`): names and final colours; the stylesheet belongs to the guest app | Draft edit → tracked |
| Price override | Snapshot (`price` + `priceOverridden`) | Draft edit → tracked |
| Sold out | Snapshot (`soldOut`, sold-out via publish, P15/U6) | Draft edit → tracked |
| **Languages** | Snapshot holds the text in every language present; **which languages are offered and the default** come from the tenant profile (`DefaultLanguage`, `SupportedLanguages`) in the **manifest** | Read fresh by the manifest builder |
| **Market pack / allergen behaviour** | Snapshot holds canonical allergen and dietary **codes**; labels, icons and the market's scheme come from the market pack named in the **manifest** and the guest app's dictionaries (ADR-19) | Read fresh by the manifest builder |
| **Schedules** | Not in the snapshot: `CURRENT.schedule` / `VER#n.schedule`, compared separately (D5-10); the **manifest** carries each live menu's schedule and the **location time zone** in which it is evaluated (D4-6) | Draft edit → tracked; time zone read fresh by the manifest builder |
| Location assignment | Not in the snapshot: `CURRENT.locationIds` / `PUB#` items | Draft edit → tracked |
| Tenant and location status ("unavailable") | **Manifest** only | Takedown (D5-13, D5-17) and location deactivation (week 6) |
| Images | Snapshot (`assetId` + rendition keys and sizes) | Image change on the item → F3 → tracked. Publishing fails with `image_unavailable` unless the image is `ready`; only ready images can be attached, so processing completion is not a change signal |

**Price override with variants (decided 2026-12-23, D7-8; built in slice 7a):** a conflict. Publishing is refused (`price_conflict`) until the owner removes the menu price or the sizes. Hidden items don't block, because they aren't in the snapshot; the check covers every visible item. So newly published snapshots never contain both. Snapshots published earlier, and restores of them, can (`price` = the override, `variants` with their catalog prices, `priceOverridden = true`); for those the guest app shows the size prices.

**[A] Archived modifier groups:** a group referenced by an item but archived in the catalog is left out of the snapshot (a retired group isn't offered to guests); a referenced group that no longer exists is left out too. Not a validation error. Revisit if archiving a group should block publishing instead.

**Image URLs (decided 2026-12-23, D7-10):** the snapshot holds rendition **keys** in the private media bucket, not URLs. Guests read copies in the public-data bucket, made after the commit (doc 04 §4.1 "Public photo copies"); the guest app derives their address from the key, so the snapshot format doesn't change.

**Deleted images on a live menu (gap of D5-18; since slice 7a):** guests read public copies (D7-10), which stay while a live menu uses the photo, so deleting an image in Media no longer breaks the live menu: guests keep seeing it until the owner publishes without it. A photo can still be missing if its public copy is lost after the source was deleted. Whether the owner should be told that a deleted photo is still visible is open (before the pilot). Text of D5-18, for reference: deleting an image in Media that a live snapshot uses leaves the live menu pointing at deleted renditions (the catalog keeps an unresolved reference without an event). Options: (a) Media refuses to delete an image used by a live snapshot (needs a Publishing "in use" check); (b) the deletion emits an event → item changed → republish needed (broken image until then); (c) accept a broken image until the next publish. Not implemented in 5c.

### 6.2 Manifest format v1 (D5-19, slice 5d)
One file per location: `data/t/{tenantId}/locations/{locationId}/manifest.json`, `Content-Type: application/json`, `Cache-Control: public, max-age=30`, object metadata `generation`. Written only by the manifest builder, always with a conditional write (doc 04 §4.1).

```json
{
  "schemaVersion": 1,
  "generation": 7,
  "status": "available",
  "timeZone": "America/New_York",
  "defaultLanguage": "en-US",
  "languages": ["en-US", "ar"],
  "marketPack": "us-pilot",
  "menus": [
    { "menuId": "…", "publishNumber": 3, "snapshotKey": "data/t/…/snapshots/….json", "schedule": { } }
  ]
}
```

- **`status`**: `available`, or `unavailable` when the tenant is not active or the location is inactive. An unavailable manifest has **only** `schemaVersion`, `generation` and `status`: no menus and no reason.
- **`menus`**: every menu whose `CURRENT` is LIVE and includes this location; empty if there is none (still `available`). `schedule` is `null` when the menu is always available. Schedules are evaluated in `timeZone`.
- **Order**: by `menuId`, for stable output only. The guest app sorts by opening state and name (D7-7).
- **Added in slice 7a (D7-9, D7-14), all optional, still version 1:** `businessName`, `locationName`, `taxInclusive` (absent until the owner chooses), `priceNote` by language, and `name` by language on each menu (the published name). Readers ignore unknown fields and accept missing ones. An unavailable manifest never has them. A note in a language the business no longer offers is left out.
- **Example files** (slice 7a): `tests/guest-files/` holds a manifest (full, minimal, unavailable), a snapshot (normal, and an old one with a price conflict) and a QR file, exactly as the backend writes them. A backend test compares them, and the guest app is tested against the same files.
- **`generation`**: the `dirtyVersion` the file was built for. For diagnostics; guests don't need it.
- Keys are serialized in sorted order, like the snapshot; the example is grouped for reading.

## 7. Backup, restore and DR
| Store | Backup | Restore test |
|-------|--------|--------------|
| PostgreSQL | Automated backups + PITR (7–35 days); Multi-AZ | Quarterly restore drill to staging |
| DynamoDB | PITR on all tables (35 days); on-demand backups before risky migrations | Quarterly restore to new table + verification |
| S3 | Versioning on media and published buckets; lifecycle to IA/Glacier; optional cross-region replication | Spot-check |
| Public projections (manifests, QR/route files) | **Rebuilt** from authoritative DynamoDB state: `rebuild-public-files` marks them, the builder writes them (D6-17); the reconciler repairs single lost events. | Part of DR runbook |
| Published snapshots (stored content, D6-16) | **Not rebuildable.** Bucket versioning (verified by the reconciler); a missing live snapshot raises an alarm and is restored from an earlier version with the recorded checksum (`restore-snapshots`); if none matches, the menu is republished (a new version, from the current draft). | Part of DR runbook |

Per-tenant restore (one tenant's accidental deletion) isn't possible with whole-table PITR. **Soft delete with a 30-day grace period** on menus/items covers the most common case. → confirm whether a requirement exists.

## 8. Local development
- PostgreSQL: Docker / Testcontainers, using the same major version as RDS (verified at environment preparation, doc 10 §3).
- DynamoDB: DynamoDB Local or LocalStack, with tables (including `TenantIndex`) created from a table definition shared by Terraform and tests.
- S3 (with versioning and conditional writes): LocalStack, or MinIO if the free edition lacks a feature.
- Background jobs: the SQS API in every environment (LocalStack locally, with `sqs` added to the existing image in week 2), so local and AWS behave the same.
- DynamoDB Local makes GSIs immediately consistent; tests simulate index lag with a decorator (doc 12 R-1).
- Full local stack: doc 10 §4.

## 9. Tenant data lifecycle across both stores (Rev 0.2)
- **Enumeration:** DynamoDB uses the `TenantIndex` GSI on every table (a Query can't reach child partitions from a parent key). PostgreSQL uses `tenant_id` on every tenant-owned row. S3 uses the `t/{tenantId}/` and `data/t/{tenantId}/` prefixes, plus QR/route keys taken from the Publishing items.
- **Deletion:** tenant guard BLOCKED and manifests unavailable at scheduling → grace period (30 days, provisional) → quiet period → each module purges its own store (projections first, then authoritative items, then verification passes at 30 min and 24 h) → S3 versions and delete markers → identities without other memberships → supervisor finalizes. Financial records (future) are anonymized, not deleted. Details: doc 07 §7, doc 08 §4.1.
- **Backups:** deleted data remains in PITR and backup copies until they expire (up to 35 days). This must be stated in the privacy policy.
