# 07 — Initial DynamoDB Access Patterns and Key Design

Tags: [S] stated · [D] derived · [A] assumption · [R] recommendation
Applies to the accepted hybrid design in [06](06-hybrid-database-architecture.md) (ADR-03).
**Revision 0.3 (DRAFT, pending approval — doc 13):** market packs, canonical allergen codes, halal/pork/alcohol fields, Arabic name normalization, schedule date overrides (draft 2026-11-21); writer, upsert, key and outbox rules (§1 principles 10–14); Publishing table redesigned (§3.3: ACTIVEJOB, JOB#{ulid}, MANIFEST, TENANTGUARD, full-state VER, WorkIndex); Media table (§3.5, X-1); deletion procedure rewritten (§7, TI-1…TI-13); no Streams (ADR-18).
Revision 0.2: tenant enumeration and deletion fixed (§1 principle 9, §7 new); Publishing table redesigned around one authoritative publication pointer (§3.3); QR identifiers raised to 128 bits (§3.3.1); LeadingKeys pattern corrected (§4).

---

## 1. Design principles [R]

1. **One table per module, single-table design inside each module.** One table for the whole system would break module data ownership (doc 05, rule 2) and couple IAM policies. Splitting further than per module wastes the benefits of single-table design.
2. **Tenant ID is the leading part of every partition key** for tenant-owned data. This makes isolation enforceable with IAM `dynamodb:LeadingKeys` (doc 09).
3. **Generic key names** (`PK`, `SK`, `GSI1PK`, `GSI1SK`) plus an explicit `entityType` attribute.
4. **Optimistic concurrency** on every mutable aggregate: `version` number attribute plus `ConditionExpression`.
5. **Sort order lives in an attribute** (`sortOrder`, fractional/lexicographic rank), **not in the sort key**. Otherwise a drag-and-drop reorder would need delete+put of many items.
6. **IDs:** ULIDs, which are sortable by time, URL-safe and generated without coordination.
7. **Item size:** keep each item well under the 400 KB limit. Translations are embedded maps at first, with a fallback to separate items if they grow (see §6).
8. Capacity: **on-demand**, PITR on, server-side encryption with a customer-managed KMS key, deletion protection on.
9. **Every tenant-owned item carries `TENANT_PK` / `TENANT_SK`**, indexed by a keys-only `TenantIndex` GSI on every table. A Query matches exactly one partition key, so `PK = T#t` can never reach child partitions such as `T#t#M#m`. Tenant-wide enumeration always uses the TenantIndex (§7).
10. **One writer (TI-2).** Every Put/Update/Delete, including transaction and batch members, goes through `DynamoItemWriter` in BuildingBlocks. SDK write calls elsewhere fail an architecture test. PartiQL is not used.
11. **No accidental upserts (TI-1).** Every `UpdateItem` sets `TENANT_PK = if_not_exists(TENANT_PK, :tpk)` and `TENANT_SK = if_not_exists(TENANT_SK, :tsk)`. Updates of existing aggregates include `attribute_exists(PK)`. Intentional upserts (`MANIFEST`, counters; `TENANTGUARD` removed by D5-13) are explicit writer options. `REMOVE` never names `PK`, `SK` or `TENANT_*`.
12. **Key character rules (TI-7).** Table key segments use `[A-Za-z0-9_-]`; `#` and `|` are delimiters only. Slugs `^[a-z0-9]+(-[a-z0-9]+)*$`, ≤ 63 characters. No user text in table keys; table keys ≤ 1,024 bytes so `TENANT_SK` fits the GSI sort-key limit. GSI1 sort keys may contain names normalized per F6 (Unicode NFKC, case folding, Arabic rules: diacritics and tatweel removed, alef/ya/ta-marbuta variants unified) and truncated to 100 characters (code points, not bytes). The writer validates.
13. **Transactional outbox relayed to Amazon SQS; no Streams in MVP-1 (ADR-18, accepted 2026-11-21).** Events and job messages are `T#{t}#OUTBOX / EVT#{ulid}` items written in the same transaction as the change; the relay sends them to SQS. Job state items are claimed with a lease when their message arrives. Unsent outbox items (and reconciler lookups) use a sparse **`WorkIndex`** (GSI2: `GSI2PK = WORK#{type}[#{status}]`, `GSI2SK = {timestamp}`) on every module table, single shard (PUB-14), removed when the work is done.
14. **Bulk pacing (TI-13).** Bulk writes are paced (≤ 200 items/s per tenant); alarm on GSI throttle events.

## 2. Access patterns (complete list for MVP)

### Catalog module
| # | Access pattern | Actor | Frequency |
|---|---------------|-------|-----------|
| C1 | Get item by ID | Admin | High |
| C2 | List all items for a tenant (paginated, ~ hundreds–low thousands) | Admin | Medium |
| C3 | List items by status (active/archived) | Admin | Medium |
| C4 | Create/update/archive item with concurrency check | Admin | Medium |
| C5 | Batch get items by IDs (publish build) | Worker | Medium |
| C6 | Get/list modifier groups for tenant | Admin | Medium |
| C7 | Get media asset metadata (moved to the Media table, §3.5) | Admin/Worker | Medium |
| C8 | Enumerate all tenant data for export/deletion (**every table, every partition**, see §7) | Worker | Rare |
| C9 | Search items by name (any language), whole tenant catalog, paged | Admin | Medium — **see §5** (implemented 2026-12-08) |

### Menus module
| # | Access pattern | Actor | Frequency |
|---|---------------|-------|-----------|
| M1 | List menus for tenant | Admin | High |
| M2 | Get full draft menu (header + sections + placements) in one query | Admin, Worker | High |
| M3 | Add/update/remove section or placement (conditional on menu version) | Admin | High |
| M4 | Reorder sections/placements | Admin | Medium |
| M5 | List menus assigned to a location | Admin, Worker | Medium |
| M6 | Find all menus/placements that use item X (impact of item change) | Worker | Medium |
| M7 | Set item availability (sold out) per location (**phase 2**, U6) | Staff | High at peak |
| M8 | Get availability for a location (**phase 2**) | Worker | High at peak |

### Publishing module
| # | Access pattern | Actor | Frequency |
|---|---------------|-------|-----------|
| P1 | Read QR code → target (tenant, location, menu?, table?). Guests read the **S3 projection**, not DynamoDB. | Projection builder, Admin | Low |
| P2 | List QR codes for tenant / location | Admin | Low |
| P3 | Read public route (`tenantSlug/locationSlug`) → tenant/location. Guests read the S3 projection. | Projection builder | Low |
| P4 | Record published version (immutable) | Worker | Low |
| P5 | List published versions for a menu (history, newest first) | Admin | Low |
| P6 | Get live menus for a location (from the authoritative state) | Manifest builder | Medium |
| P7 | Ensure QR code / slug uniqueness across the platform | Admin | Low |
| P8 | Create, claim and complete publish jobs; find stuck jobs across tenants | API, Worker, Reconciler | Medium |
| P9 | Commit a publication atomically (guard + pointer + version + location index + job + lock + outbox) | Worker | Low |
| P10 | Mark, claim and clear per-location manifest state | Worker | Medium |
| P11 | Poll and dispatch outbox events and pending projections | Worker | High (polling) |

### AI module (phase 2)
| # | Access pattern | Actor |
|---|---------------|-------|
| A1 | Create job; update status | API/Worker |
| A2 | Get job + its suggestions | Admin |
| A3 | List recent jobs for tenant | Admin |
| A4 | Auto-expire old jobs/suggestions (TTL, e.g., 30 days) | System |

## 3. Key design

> **Implementation note (week 3, 2026-12-02):** physical table names are `{prefix}-{table}`, with the prefix from configuration: `menux-local` locally, **`menux-{env}`** on AWS (product owner, 2026-12-05; replaces the earlier `ms-{env}-*` names, which predated the rename to MenuX). Every table gets the keys-only `TenantIndex` and the sparse keys-only `WorkIndex` (GSI2); `GSI1` (projection ALL [D]) only where listed.

### 3.1 Table `menux-{env}-catalog`

| Entity | PK | SK | GSI1PK | GSI1SK | Notes |
|--------|----|----|--------|--------|-------|
| Item | `T#{tenantId}` | `ITEM#{itemId}` | `T#{tenantId}#ITEMSTATUS#{status}` | `{nameNormalized}#{itemId}` | Attributes: name{lang}, description{lang}, price `{amount, currency}` (extensible price object, U10; `amount` in minor units), variants[], modifierGroupIds[], allergens[] (**canonical codes**, shown through the market pack's scheme), dietary[], containsPork?, containsAlcohol?, halalStatus? (optional; rules pending UAE research), calories? (optional), imageAssetId, status, version, updatedAt, updatedBy. `GSI1SK` = name normalized per F6, truncated to 100 characters |
| Modifier group | `T#{tenantId}` | `MODGRP#{groupId}` | — | — | options[] embedded (name{lang}, priceDelta as `{amount, currency}` — same price object, approved 2026-12-02), min/max selections |
| Catalog settings | `T#{tenantId}` | `SETTINGS` | — | — | marketPack, default language, supportedLanguages (incl. `ar`), allergenScheme (from the market pack; ADR-19, accepted 2026-12-02) |

Pattern mapping:
- C1 `GetItem(PK=T#t, SK=ITEM#i)`
- C2 `Query(PK=T#t, SK begins_with ITEM#)` paginated
- C3 `Query(GSI1, GSI1PK=T#t#ITEMSTATUS#ACTIVE)` — sorted by name for admin lists
- C4 `PutItem/UpdateItem ... ConditionExpression version = :expected`
- C5 `BatchGetItem` (≤ 100 keys per call; chunk)
- C6 `Query(PK=T#t, SK begins_with MODGRP#)`
- C7 → Media table (§3.5)
- Item and modifier-group writes put an `ItemChanged`/`ItemArchived`/`ModifierGroupChanged` outbox item in the same `TransactWriteItems` (principle 13; F3 approved 2026-12-06, built in week 4).
- C8 `Query(TenantIndex, TENANT_PK=T#t)` (§7). `Query(PK=T#t)` happens to cover the catalogue today because all catalogue items sit in the root partition, but the rule is uniform across tables, so a future child partition can't silently escape deletion.

> **Implementation notes (week 3 slice 2, 2026-12-05; [D] unless tagged):**
> - Item and group keys: `SK = ITEM#{uuid}` / `MODGRP#{uuid}`; `GSI1PK = T#{tenantId}#ITEMSTATUS#{ACTIVE|ARCHIVED}`; `GSI1SK = {F6-normalized default-language name}#{itemId}`. The API uses lower-case statuses (`active`, `archived`); archive and restore change `GSI1PK`. Items and groups are archived and restored, never hard-deleted by editors (FR-CAT-01).
> - Every change is a versioned full replace (`Replace` with the version the editor loaded); a stale version returns `409` with code `version_conflict` (T9, proposed default, not approved).
> - `price` is optional when the item has variants; each variant then carries its own price (FR-CAT-02). Modifier option `priceDelta` defaults to 0 and may be negative.
> - **Catalog settings are not stored yet:** `GET /api/catalog/settings` is derived from the tenant row (`market_pack`, currency, languages; PostgreSQL is the source of truth) and the market pack. A `SETTINGS` item is added only when a catalog-specific setting exists, so the two stores can't drift.
> - Canonical allergen codes: union of the FDA nine [S] and a Codex/GSO-based list for the UAE skeleton [A] (`gluten_cereals`, `sulphites`; to verify, L3). Dietary codes `vegetarian`, `vegan`, `gluten_free` [A]: provisional. `halalStatus` values `halal` / `not_halal` [A] pending L3. **Product owner, 2026-12-06 (doc 13 §1f D3-9): these stay assumptions requiring verification and must not be represented as legally verified** (the catalog settings API lists them under `toVerify`).
> - ~~`ItemChanged`/`ItemArchived` outbox items are not written yet~~ **Built in week 4 slice 2 (2026-12-06, F3 approved, D3-6):** the catalog table has an outbox (`T#t#OUTBOX` / `EVT#{id}`, relayed to SQS `events`). Every successful write puts exactly one event in the same `TransactWriteItems`: item create and content update → `catalog.item_changed` (`ItemChangedEvent{itemId, version}`), item archive/restore → `catalog.item_archived` (`{itemId, version, archived}`), group create/update/archive/restore → `catalog.modifier_group_changed` (`{groupId, version}`); payloads in `Catalog.Contracts/CatalogEvents.cs`. A stale version, validation error or missing item writes nothing (the transaction fails as a whole). **Confirmed by the product owner 2026-12-06 (doc 13 §1f D3-6 clarification):** image upload, processing, rendition generation and deletion in Media emit no catalog events; attaching or replacing an item's image (`imageAssetId`) is an item edit and emits `ItemChanged`, and guests see it only after the next publish. Creating, updating, archiving or restoring a modifier group emits `ModifierGroupChanged`; if no item uses the group, no menu is affected. Purges delete through `DeleteBatchAsync` and write no OUTBOX items.
> - Tenant purge (C8): each pass deletes up to 500 keys found through `TenantIndex` via `DynamoItemWriter.DeleteBatchAsync`; registered as module `catalog`.
> - **Item image (week 3 final slice, 2026-12-06; FR-CAT-01):** optional attribute `imageAssetId` (a Media asset ID). Checked through `IMediaApi.UnavailableImagesAsync` when it is set or changed: it must be the current tenant's image and `ready`; pending, processing, awaiting-upload, rejected, unknown and other tenants' IDs return `400` on `imageAssetId`. **Deleting an image doesn't change the item (option A, product owner 2026-12-06):** the reference stays and becomes unresolved; the editor sees `404` from `GET /api/media/{id}`, shows "image missing" and can pick a replacement. Unchanged references aren't re-checked, so an item with a deleted image can still be saved, cleared or given a new image. Media has no dependency on Catalog or Menu Authoring.

> **Partition size note:** all of a tenant's catalogue in one partition key is fine: items are small, throughput per partition (3,000 RCU / 1,000 WCU) is far above admin traffic, and there's no LSI (so no 10 GB item-collection limit). Revisit only for tenants with tens of thousands of SKUs ("shops"?).

### 3.2 Table `menux-{env}-menus`

| Entity | PK | SK | GSI1PK | GSI1SK | Notes |
|--------|----|----|--------|--------|-------|
| Menu header | `T#{tenantId}` | `MENU#{menuId}` | — | — | name{lang}, status (DRAFT/PUBLISHED/ARCHIVED), draftVersion, lastPublishedInfo (**display-only projection**; the authoritative pointer is in Publishing, §3.3), hasUnpublishedChanges, **changeSeq** (only increases: every draft edit and every catalog change event; D5-2), **publishedChangeSeq** (the `changeSeq` of the last publish that cleared the flag), **publicationRevision** (highest `CURRENT.pointerRevision` the Menus module applied; D5-15), locationIds (set), schedule {weekly windows, dateOverrides[]}, version |
| Location assignment | `T#{tenantId}` | `LOCMENU#{locationId}#{menuId}` | — | — | written in the same transaction as the header's `locationIds` |
| Reactivation record (slice 6c, D6-12) | `T#{tenantId}` | `REACTIVATION` | — | — | handledStatusVersion: the newest tenant `status_version` whose reactivation marked every menu; written only after the marking, only grows (created with `attribute_not_exists`, then updated while older); removed by the tenant purge |
| Menu meta (in menu partition) | `T#{tenantId}#M#{menuId}` | `META` | — | — | small copy: draftVersion (the concurrency anchor for the whole menu) |
| Section | `T#{tenantId}#M#{menuId}` | `SEC#{sectionId}` | — | — | name{lang}, description{lang}, sortOrder, visibility |
| Placement | `T#{tenantId}#M#{menuId}` | `PLC#{sectionId}#{itemId}` | `T#{tenantId}#I#{itemId}` | `M#{menuId}#{sectionId}` | sortOrder, priceOverride? as `{amount, currency}` (per-menu override, U3/P12; same price object, approved 2026-12-02), hidden?, soldOut? (U6, applied on publish), badge? |
| Availability (phase 2, U6) | `T#{tenantId}#L#{locationId}` | `AVAIL#{itemId}` | — | — | soldOut: true, until?, setBy; TTL on `until` |

Pattern mapping:
- M1 `Query(PK=T#t, SK begins_with MENU#)`
- M2 `Query(PK=T#t#M#m, ConsistentRead=true)` returns META + all sections + placements; client sorts by `sortOrder`. Typical menu < 300 items, a few hundred KB → 1–2 pages.
- M3 `TransactWriteItems`: [ConditionCheck/Update `META` version = expected, increment] + [Put/Update/Delete section or placement] + [Update header `hasUnpublishedChanges=true`]. This gives **menu-level optimistic locking** (FR-MENU-09). **Header edits** (name, locations, schedule) use the same pattern and also increment `META.draftVersion`, so the publish snapshot check covers them (PUB-4). Maximum 90 locations per menu (doc 11 T7; F4 approved 2026-12-06, D4-4).
- M4 Reorder = update `sortOrder` on the moved item(s) only (fractional rank), in the same transaction pattern.
- M5 `Query(PK=T#t, SK begins_with LOCMENU#{l}#)`
- M6 `Query(GSI1, GSI1PK=T#t#I#{i})` → menus/sections where item is placed. Eventually consistent: never the only evidence that a menu is *not* affected (D5-20).
- M6b Coverage check (D5-20): for each menu M6 didn't show, `GetItem` header (consistent) and, if `changeSeq` is unchanged, `Query(PK=T#t#M#m, SK begins_with PLC#)` (consistent) for the changed items; missed → `UpdateItem ADD changeSeq 1 SET hasUnpublishedChanges = :true` with condition `changeSeq = :remembered` (missing = 0).
- M7 `PutItem/DeleteItem` on AVAIL; then API rewrites the location's `availability.json` (debounced).
- M8 `Query(PK=T#t#L#l, SK begins_with AVAIL#)`

**Design (2026-12-27, doc 13 §1l; FR-MENU-13):** optional header attribute `design` = `{template, version, options{}, typography?{key, version}}`, names from the approved list only; missing = the standard look. Changed through M3 like every header edit; no new access pattern.

**Schedule rules (approved 2026-12-06, doc 13 §1g D4-6; FR-MENU-06):** the header's `schedule` holds weekly windows and `dateOverrides[]`. Times are local to each assigned location (`locations.timezone`, IANA); windows may cross midnight ([D] a 22:00–02:00 window belongs to the weekday it starts on); a date-range override replaces the weekly windows for its dates and is either `closed` or has its own windows; no schedule means always available. The sold-out flag (`soldOut` on the placement) takes effect at the next publish (D4-1); real-time availability (`AVAIL#`) stays phase 2.

**Why a separate menu partition (`T#t#M#m`) instead of putting sections in `T#t`:** M2 can load the whole draft in one query without reading the rest of the tenant, and all writes to one menu go to one partition. Menu headers stay in the tenant partition so M1 (list menus) is a single query. **Child partitions (`T#t#M#m`, `T#t#L#l`) can't be found by querying `PK=T#t`**, so tenant-wide enumeration uses the TenantIndex (§7), not parent items.

> **Implementation notes (week 4 slice 1, 2026-12-06; branch `week4/menu-authoring`):**
> - Implemented as specified: header + `LOCMENU#` in `T#t`; `META`, `SEC#`, `PLC#{sectionId}#{itemId}` in `T#t#M#m`; GSI1 on placements (`T#t#I#{itemId}` / `M#{menuId}#{sectionId}`) for M6 (used by the F3 consumer, next slice). All writes through `DynamoItemWriter`.
> - **M3 for every change:** one `TransactWriteItems` = META `Update` with `version = expected` (increments it) + header `Update` (`draftVersion` mirror, `hasUnpublishedChanges = true`, `updatedAt/By`) + the changed entries. Header edits (name, description, locations, schedule, archive/restore) use the same path (PUB-4). A stale or concurrent change returns `409` with `code = version_conflict` and `currentVersion` (T9, D4-3); the client sends `draftVersion` with every change and gets the whole updated draft back.
> - **M4:** `sortOrder` is a fractional rank (base-62 digits, ordinal order, never ending in `0`); a move rewrites only the moved entry. Moving a placement to another section deletes and re-creates it (its key contains the section) with its settings.
> - Placements: one per item and section; only **active** items of the tenant can be placed (`ICatalogApi.UnavailableItemsAsync`, new in `Catalog.Contracts`); items archived later stay placed. Per-menu `priceOverride` uses the tenant's currency (U3/P12).
> - Location assignment: `ITenancyApi.LocationsBelongToTenantAsync`; at most 90 (F4). [D] At most 98 assignment changes per request (transaction size).
> - Schedules (D4-6): stored on the header as `weekly[{day,start,end}]` and `dateOverrides[{from,to,closed,windows[]}]`. [D] start = end is rejected; overlapping overrides are rejected; an empty schedule is stored as none (always available); without weekly windows a menu is available all day on days without an override. **Evaluating** a schedule against a location's local time happens in the public app (week 7), where the timezone tests belong.
> - Sold-out (D4-1): `PUT …/items/{itemId}/sold-out` needs `item.sold_out`; it bumps META like any draft change. [D] A location-scoped member may change it only on menus whose assigned locations are all within their scope.
> - Status: `draft` / `archived` [D]; archived menus are read-only until restored. Whether a menu is live comes from Publishing (week 5).
> - [D] Removing a section removes its placements in the same transaction (at most 97 items; otherwise remove items first). Menus purge: module `menus` (TenantIndex, child partitions included).
> - **Catalog change events (week 4 slice 2, F3):** `CatalogChangeHandler` (worker, SQS `events`) finds affected menus with M6 (`ModifierGroupChanged`: the items that reference the group now, via `ICatalogApi.ItemsUsingModifierGroupAsync`) and sets `hasUnpublishedChanges = true` on each existing header with an `attribute_exists` update. **It never changes `META` or `draftVersion`** (product owner, 2026-12-06), so a catalog change never causes an unnecessary `409` for an editor. *Amended 2026-12-09 (doc 13 §1h D5-2):* the same update also does `ADD changeSeq 1`. No inbox: setting the flag is idempotent and order-independent, and a duplicate message only increments `changeSeq` again, which errs on the safe side; the payload `version` is diagnostic only. Missing headers are skipped (never created); non-active tenants are dropped by the consumer. **Resolved 2026-12-09 (D5-2), implemented in week 5:** draft edits also `ADD changeSeq 1` in their M3 transaction; the Menus handler for `MenuPublicationCommitted` clears the flag only with `changeSeq = sourceChangeSeq` (doc 04 §4.1); protected test doc 10 §12.2 item 4.
> - **Header counters (slice 5b; D5-2, D5-15, D5-16) [D]:** `changeSeq`, `publishedChangeSeq` and `publicationRevision` are never written from a header copy the application read: draft edits exclude them from their SET list and use `ADD changeSeq 1` (the catalog and publication handlers don't touch `META`, so the M3 version check can't see their writes). A missing attribute counts as 0 (no backfill). Header writers (checked against `MenuStore` after implementation, 2026-12-15): create, `CreateMenu` (`changeSeq = 0`); draft edit, `UpdateHeader` in the `ChangeAsync` transaction (`ADD changeSeq 1`, flag always `true`); catalog event, `MarkCatalogChangedAsync` (`ADD changeSeq 1`, flag `true`); clear for PUBLISH/UNCHANGED, `ClearUnpublishedAsync` (flag `false`, `publishedChangeSeq`, `publicationRevision`; the only code that sets the flag to `false`); ROLLBACK/UNPUBLISH, `MarkPublicationChangedAsync` (flag `true`, `publicationRevision`); tenant purge (delete). Conditions in doc 04 §4.1. Guarded by `MenuFlagWriterTests` (source) and `MenuChangeSeqTests` (behaviour, including lost updates from a stale header copy). In a draft edit, only a changed `META` version returns `409`; a `TransactionConflict`, or a failed condition with `META` unchanged, is retried with a fresh read (3 attempts, then `503`, nothing written).

### 3.3 Table `menux-{env}-publishing` (Rev 0.3 draft)

There is one authoritative publication record per menu (`CURRENT`). The location index items are written only in the same transaction. A per-menu `ACTIVEJOB` lock serializes PUBLISH, ROLLBACK and UNPUBLISH. Per-location `MANIFEST` state drives projection; commits are fenced by the PostgreSQL tenant status (D5-7, D5-13; no `TENANTGUARD`). Flow and failure handling: doc 04 §4.1.

| Entity | PK | SK | GSI1PK / GSI1SK | WorkIndex GSI2PK / GSI2SK (sparse) | Notes |
|--------|----|----|-----------------|------------------------------------|-------|
| **Menu publication pointer (authoritative)** | `T#{t}#M#{m}` | `CURRENT` | — | — | status (LIVE/UNPUBLISHED), publishNumber, snapshotKey, checksum, sourceDraftVersion, sourceChangeSeq, liveDraftVersion, locationIds, schedule, publishedAt/By, pointerRevision, rolledBackTo?, menuName (map by language; D7-14, slice 7a; read from the snapshot when missing) |
| Published version (immutable) | `T#{t}#M#{m}` | `VER#{zero-padded n}` | — | — | snapshotKey, checksum, sourceDraftVersion, sourceChangeSeq, **locationIds, schedule**, publishedAt/By, itemCount, jobId, rolledBackTo?, priceConflict? (D7-8, slice 7a; read from the snapshot when missing), snapshotPurged?/purgedAt? (retention D5-5; can't be restored any more), snapshotRemovedAt? (its file is gone; this item stays) |
| Active-job lock | `T#{t}#M#{m}` | `ACTIVEJOB` | — | `WORK#ACTIVEJOB` / `{createdAt}#{menuId}` (slice 6c; for the reconciler, D6-15) | jobId, type, draftVersion? (PUBLISH), targetPublishNumber? (ROLLBACK), createdAt; exists only while a job is non-terminal; one older than 15 min whose job is missing or finished is released by the reconciler |
| Archive guard (slice 6a, D6-6) | `T#{t}#M#{m}` | `ARCHIVEGUARD` | — | — | closedDraftVersion: the newest draft version an archive was allowed for; only grows; written and checked only inside P8 and P8a; removed by the tenant purge |
| Publish job | `T#{t}#M#{m}` | `JOB#{ulid}` | — | `WORK#JOB#{status}` / `{updatedAt}` while REQUESTED, BUILDING or COMMITTED | type (PUBLISH/ROLLBACK/UNPUBLISH), status (REQUESTED/BUILDING/COMMITTED/LIVE/UNCHANGED/SUPERSEDED/FAILED), errors?, draftVersion?, sourceChangeSeq? (captured at build, before catalog reads), requeuedAt? (reconciler, D6-15), targetPublishNumber? (ROLLBACK), expectedRevision (PUBLISH: set at the claim; ROLLBACK, UNPUBLISH: from the request, D6-1), leaseOwner (diagnostics), **leaseToken** (new random value per claim; every job write after the claim is conditional on it, D5-18), leaseUntil, attempt, affectedLocations, awaitVersions (map location → awaited generation, stored once; D5-19), error, requestedBy, `ttl` (90 days after terminal) |
| Location publication index | `T#{t}#L#{l}` | `PUB#{m}` | — | — | publishNumber, pointerRevision; only written in the same transaction as `CURRENT` |
| Location manifest state | `T#{t}#L#{l}` | `MANIFEST` | — | `WORK#MANIFEST` / `{dirtySince}` while dirty | dirtyVersion (**the generation**, D5-9), builtVersion, builtStatusVersion (tenant `status_version` the builder read; D5-13), builtInputs (hash of the Tenancy inputs the build used; slice 6c, D6-14), requeuedAt? (reconciler), builtETag, dirty, **waitingJobs** (string set `{menuId}/{jobId}`: every COMMITTED job waiting for this location; D5-19), buildLeaseOwner (new random value per claim), buildLeaseUntil (epoch ms), lastMarkReason, builtAt, requeuedAt (epoch ms; last retry of a stuck build). Created by the first marking (`ADD dirtyVersion 1` is an intended upsert, slice 5c) |
| ~~Tenant guard~~ | `T#{t}` | ~~`TENANTGUARD`~~ | — | — | **Removed 2026-12-11 (D5-13):** no DynamoDB tenant guard; the commit is fenced by `RunWhileTenantActiveAsync` (PostgreSQL) and a suspension takes menus down through the takedown handler (doc 04 §4.1) |
| Publish idempotency key | `T#{t}#M#{m}` | `IDEMP#{key}` | — | — | jobId, userId, draftVersion? (PUBLISH), requestHash, expiresAt (now + 24 h), `ttl` (cleanup only); written in the job-request transaction with `attribute_not_exists(PK) OR expiresAt < :now` (D5-11), or alone for a joined job (same condition; D5-18) |
| QR code (authoritative; slice 6e, D6-20) | `QR#{code}` | `QR` | `T#{t}` / `QR#{l}#{code}` | `WORK#PROJ` / `{updatedAt}#{tenantId}` while projection pending | tenantId, locationId, name (1–40 characters), status (ACTIVE/REVOKED), tenantSlug, locationSlug, revision (raised by every change), projectedRevision (the revision whose file was written), requeuedAt? (reconciler), createdAt/By, revokedAt/By. No menu ID: a code identifies a location (D6-20). The code itself is only in `PK` |
| QR create idempotency key (slice 6e) | `T#{t}#L#{l}` | `QRIDEMP#{key}` | — | — | code, userId, requestHash, expiresAt (now + 24 h), `ttl` (cleanup only); written in the create transaction with `attribute_not_exists(PK) OR expiresAt < :now`, like `IDEMP#` |
| Public route | `ROUTE#{tenantSlug}#{locationSlug}` | `ROUTE` | `T#{t}` / `ROUTE#{l}` | `WORK#PROJ` / `{updatedAt}#{tenantId}` while pending | locationId, tenantSlug, locationSlug, revision, projectedRevision, createdAt; created with a location's first QR code (D6-20); redirectTo? after a slug rename (slugs can't change yet) |
| Outbox event | `T#{t}#OUTBOX` | `EVT#{ulid}` | — | `WORK#OUTBOX` / `{createdAt}` until dispatched | type, payload, `ttl` (7 days after dispatch) |

All items carry `TENANT_PK`/`TENANT_SK` (§7), including `QR#` and `ROUTE#`. Removing the WorkIndex attributes never touches keys or `TENANT_*` (principle 11).

Pattern mapping:
- **P1** `GetItem(PK=QR#c, SK=QR)` by the projection builder and admin. Guests read `data/qr/{code}.json` from the CDN.
- **P2** `Query(GSI1, GSI1PK=T#t, GSI1SK begins_with QR#{l}#)`
- **P3** `GetItem(PK=ROUTE#ts#ls, SK=ROUTE)` by the projection builder. Guests read `data/routes/...json`.
- **P4** `Put VER#n ... attribute_not_exists(PK)`, only inside P9; never updated by a rollback. Read one version for a rollback: `GetItem` (consistent).
- **P5** `Query(PK=T#t#M#m, SK begins_with VER#, ScanIndexForward=false)`
- **P6** `Query(PK=T#t#L#l, SK begins_with PUB#)` → `BatchGetItem(ConsistentRead=true)` of each menu's `CURRENT` → manifest.
- **P7** Uniqueness: `PutItem attribute_not_exists(PK)` on `QR#`/`ROUTE#`; a code is first reserved in the PostgreSQL registry `publishing.qr_code_hashes` (D6-22), so a code is never issued twice, also after its item was deleted. Create (slice 6e): `TransactWriteItems` [Upsert `QRIDEMP#` (condition above); Create `QR#`; Put outbox `publishing.public_route_project`]. Revoke: `UpdateItem` `SET status = REVOKED, revokedAt, revokedBy, GSI2PK, GSI2SK ADD revision 1` with condition `status = ACTIVE`, and its outbox item in one transaction. Projection: the worker writes the file of the revision it read, then `SET projectedRevision = :r REMOVE GSI2PK, GSI2SK` with condition `revision = :r`; a newer change keeps the item pending and its own message writes the newer file. **Global keys and other businesses (slice 6e):** `DynamoItemWriter` adds `TENANT_PK = :owner` to every update, replace, delete and condition check of a `QR#`/`ROUTE#` item (`attribute_not_exists(PK) OR …` where the write may create), so one business can't change another's entry. Slug rename = transaction: put the new route, turn the old one into a redirect (grace period). Source of truth for slugs: PostgreSQL `tenancy.locations`.
- **P8** Jobs. Request: `TransactWriteItems` [Put `ACTIVEJOB` (`attribute_not_exists`), Put `JOB#{ulid}`]. On lock conflict, `GetItem ACTIVEJOB`: the same request → return its job; else 409. The request transaction also puts the `IDEMP#` and `OUTBOX` items (`PublishJobRequested`) and, since slice 6a, has ConditionChecks: ROLLBACK/UNPUBLISH `CURRENT` `pointerRevision = :seen`; PUBLISH/ROLLBACK `ARCHIVEGUARD` `attribute_not_exists(PK) OR closedDraftVersion < :draftVersion`. Claim (on receiving the SQS message): `UpdateItem` with condition `status = REQUESTED OR (status = BUILDING AND leaseUntil < :now)`; a failed condition means a duplicate or finished job, so the message is deleted. Reconciler: `Query(GSI2, GSI2PK = WORK#JOB#…)` for jobs older than a threshold → re-enqueue via the outbox.
- **P8a** Archive check (slice 6a, D6-6): `TransactWriteItems` [Put or Update `ARCHIVEGUARD` (conditional on the value read, max 3 attempts); ConditionCheck `CURRENT` `attribute_not_exists(PK) OR status <> LIVE`; ConditionCheck `ACTIVEJOB` `attribute_not_exists(PK)`].
- **P8b** Cleanup of old versions (slice 8e-7, D8-10): `TransactWriteItems` [ConditionCheck `CURRENT` pointerRevision; ConditionCheck `ACTIVEJOB` `attribute_not_exists(PK)`; Update up to 50 `VER#n` (`attribute_not_exists(purgedAt)`)]. While files are deleted: Put `ACTIVEJOB` with type `CLEANUP` (`attribute_not_exists(PK)`), no job item.
- **P9** Commit (inside the tenant fence, D5-7/D5-13): `TransactWriteItems` [Update `CURRENT` (`attribute_not_exists(PK) OR pointerRevision = :expected`); Put `VER#n`; Put/Delete `PUB#` (changed locations); Update job (status = BUILDING AND leaseToken = :mine; D5-18); Delete `ACTIVEJOB` (jobId = :job); Put outbox event]. ROLLBACK writes a new `VER#n` with the values of `VER#k` and `rolledBackTo = k`; UNPUBLISH writes no `VER#`. 5 fixed actions + one `PUB#` per old or new location ≤ 100 → **validation limit: 90 locations per menu**.
- **P10** Manifest state. Mark: `UpdateItem ADD dirtyVersion :one SET dirty = :true, dirtySince = if_not_exists(dirtySince, :now), GSI2PK = :work, GSI2SK = :now` (an intentional upsert; tags set by the writer). Claim: condition `dirty = :true AND (attribute_not_exists(buildLeaseUntil) OR buildLeaseUntil < :now)`. Clear: a transaction of `SET builtVersion = :v, dirty = :false REMOVE GSI2PK, GSI2SK, waitingJobs, buildLeaseOwner, buildLeaseUntil` with condition `dirtyVersion = :v AND buildLeaseOwner = :me` and the `publishing.live_check` outbox item for the jobs that waited (D5-19); **on failure** the owner rebuilds the newer generation, or, if it lost the lease, re-marks (`ADD dirtyVersion 1`, only if the item exists). As built, the dirty time is the `GSI2SK` of the latest marking; there is no separate `dirtySince`. Retry of a stuck build (2026-12-19, doc 04 §4.1 step 5): a transaction of `SET requeuedAt = :now` with condition `dirty = :true AND GSI2SK < :now-15min AND (no lease OR buildLeaseUntil < :now) AND (no requeuedAt OR requeuedAt < :now-15min)` and the `ManifestDirty` outbox item; it changes neither the generation nor `GSI2SK`. Marking for a committed job: the mark conditional on the generation read before, `ADD waitingJobs`, and a `ConditionCheck` that the job is COMMITTED.
- **P11** Outbox relay: `Query(GSI2, GSI2PK = WORK#OUTBOX)`, oldest first → `SendMessageBatch` to the target SQS queue → `REMOVE GSI2PK, GSI2SK` (+ `ttl`). Projections are enqueued the same way.
- **P12** Pending projections (slice 6e): `Query(GSI2, GSI2PK = WORK#PROJ, GSI2SK < :before)`; the business is the suffix of `GSI2SK` (the keys don't name it). The reconciler re-requests one pending over 15 minutes (`SET requeuedAt` and a new outbox message, conditional on the item existing).

#### 3.3.1 QR code identifiers (ADR-11)
- **128 random bits** from a cryptographically secure generator (`System.Security.Cryptography.RandomNumberGenerator`), base64url-encoded without padding → **22 characters** (requirement: ≥ 96 bits). Check legibility at the smallest supported print size.
- Never derived from tenant, location or table IDs; never sequential; **never reused**, also after revocation or the business's deletion (D6-22): every code is first reserved in the permanent registry `publishing.qr_code_hashes` (SHA-256 only, never the code or the business), then created with a conditional put; a code already used is discarded and another drawn (at most 5 attempts).
- The alphabet matches the key character rules (principle 12), so the code can be parsed from `PK` during deletion. The CloudFront Function rejects anything that doesn't match `^[A-Za-z0-9_-]{22}$`.
- Codes are **public bearer identifiers, not secrets**. Entropy stops discovery of *other* codes by guessing; it doesn't protect a code that has been seen.
- Rate limiting and miss detection: doc 09 §4.6.

### 3.4 Table `menux-{env}-ai` (phase 2 — created with AI menu import)
| Entity | PK | SK | Notes |
|--------|----|----|-------|
| Job | `T#{tenantId}` | `JOB#{ulid}` | type, status, inputRef (S3), model, promptVersion, createdBy, `ttl` |
| Suggestion | `T#{tenantId}#JOB#{jobId}` | `SUG#{n}` | target (item/section), proposed fields, status (PENDING/ACCEPTED/REJECTED), `ttl` |

A3 = `Query(PK=T#t, SK begins_with JOB#, ScanIndexForward=false, Limit=20)` (ULIDs sort by time).

### 3.5 Table `menux-{env}-media` (Rev 0.3, X-1)

| Entity | PK | SK | WorkIndex (sparse) | Notes |
|--------|----|----|--------------------|-------|
| Upload session | `T#{t}` | `UPLOAD#{ulid}` | — | presigned key `t/{t}/uploads/{assetId}`, expected content type and maximum size, expiresAt, `ttl` |
| Media asset | `T#{t}` | `MEDIA#{assetId}` | `WORK#MEDIA` / `{updatedAt}` while PENDING | status (PENDING/PROCESSING/READY/REJECTED), renditions{size: key under `t/{t}/processed/`}, contentType, bytes, width, height, leaseOwner, leaseUntil, attempt, createdBy |
| Outbox event | `T#{t}#OUTBOX` | `EVT#{ulid}` | `WORK#OUTBOX` / `{createdAt}` until dispatched | e.g., `MediaReady` |

Patterns: **MD1** get asset (`GetItem`); **MD2** create upload session (`PutItem`) → client PUTs to S3 with the presigned URL → **MD3** "complete upload" call sets the asset to PENDING (adds WorkIndex attributes); **MD4** worker claims (`status = PENDING`, or PROCESSING with an expired lease), validates magic bytes, strips EXIF, writes WebP renditions, sets READY or REJECTED and removes the WorkIndex attributes; **MD5** list assets (`Query begins_with MEDIA#`). All items carry `TENANT_*`.

> **Implementation notes (week 3 slice 3, 2026-12-06; [D] unless tagged):**
> - **Upload session merged into the asset item:** `MEDIA#{assetId}` starts as `awaiting_upload` with a `ttl` (upload URL lifetime + 1 day) instead of a separate `UPLOAD#` item, so confirming is one conditional transition. API statuses are lower-case (`awaiting_upload`, `pending`, `processing`, `ready`, `rejected`). Source key `t/{t}/uploads/{assetId}/original` (a per-asset prefix, so all versions can be purged by prefix); renditions `t/{t}/processed/{assetId}/{width}.webp`.
> - **No `WORK#MEDIA` WorkIndex entry:** dispatch is SQS (ADR-18): "complete upload" writes the asset transition, the usage change and an `OUTBOX` item (`T#{t}#OUTBOX` / `EVT#{uuid}`, `WORK#OUTBOX`) in one `TransactWriteItems` (ADR-18 §3). A DynamoDB outbox relay (`DynamoOutboxRelay`, worker) reads the WorkIndex, sends `media.process_asset` (asset ID only) with the same attributes as the PostgreSQL relay, then removes the WorkIndex attributes and sets a 7-day `ttl`. The WorkIndex is read only by the relay, never as a job queue.
> - **Processing (MD4):** the handler acts only on `pending` (or `processing` with an expired lease); the lease (120 s) guards against two workers, not as the queue. A transient failure releases the lease and lets SQS retry; after 3 attempts [D] the asset is rejected as `processing_failed`. Validation: size, magic bytes must match the declared type, pixel limit 40 MP [D] (decompression bombs), decode; EXIF orientation applied; renditions re-encoded as WebP (quality 80), which strips all metadata; never upscaled. Rejected sources are deleted; ready sources are kept privately (never served) (decided 2026-12-06).
> - **Upload policy (decided, product owner 2026-12-06, doc 13 §1f D3-8):** maximum 10 MB per original, JPEG/PNG/WebP, original preserved, renditions 400 and 1200 px wide (never upscaled); all are configuration (`Media` section). **Deviation from doc 09 §5:** a presigned `PUT` binds key, content type and expiry but cannot enforce a maximum size; size is enforced when the upload is confirmed (`HEAD`; oversize → deleted) and again by the worker. **T10 approved 2026-12-06:** presigned `POST` (with `content-length-range`) in the AWS phase.
> - **Storage usage and entitlement (FR-MEDIA-04, product owner 2026-12-06: seam only, no limit):** item `USAGE#STORAGE` (F5 counter upsert) with `storedBytes`, `pendingBytes`, `totalBytes`, `assetCount`, `rev`. Every change is in the same transaction as the asset transition, guarded by the asset version, so retries, double confirms, duplicate messages and concurrent uploads can't count twice: confirm adds pending bytes; ready moves them to stored (source + renditions); rejected releases them; delete releases stored bytes; unconfirmed uploads count nothing. `IStorageEntitlement` takes the limit from `Media:StorageLimits:{plan_key}`; **no entry = unlimited, and none is configured** (no quota value decided, U7). When a limit is configured, confirmation adds a condition `totalBytes <= limit − size` to the usage item, so concurrent uploads can't overshoot it. No billing or pricing logic.
> - **Reconciliation:** `MediaUsageReconciler` (per tenant) compares the counters with values recomputed from the asset items and with all object versions under `t/{t}/`; it reports orphan and missing objects. Repair rewrites the counters only if `rev` is unchanged since it read them, and deletes unreferenced objects older than 48 h [D]. Not scheduled yet [R]: run it per tenant from a scheduled job when the AWS phase adds a scheduler.
> - Tenant purge (C8): module `media` deletes every object version under `t/{t}/`, then the items through TenantIndex (deletion module 5).
> - Assets in `pending`/`processing` can't be deleted (`409 asset_busy`). Uploads and deletes need `catalog.edit` (no separate media permission) [D].
> - `IMediaApi.UnavailableImagesAsync` (2026-12-06, replaces the slice-3 `UnusableAssetsAsync`): only `ready` images are available to other modules; everything else, including missing and other tenants' IDs, is unavailable. Media never learns who references an image.
> - **Renditions: no upscaling (decision, product owner 2026-12-06).** Up to two WebP renditions, 400 px and 1200 px wide, each capped at the source width and never enlarged: sources ≥ 1200 px get 400 + 1200, sources 400–1199 px get 400 + one at the source width, sources < 400 px get one at the source width. Stored bytes are always the actual sizes of the original plus the renditions produced (three objects for sources ≥ 400 px wide).

> **Slice-3 review (2026-12-06):** what is guaranteed, and what isn't yet. Tests: `MediaUploadTests`, `MediaRecoveryTests`.
> - **Durable enqueue (ADR-18 §3): no failure window.** The status change, the usage change and the `OUTBOX` item commit in one `TransactWriteItems`; there is no separate "publish" step that can be lost. If SQS is unreachable the item stays in the WorkIndex and the next relay pass sends it; a crash after sending but before marking sends it again, and the handler ignores the duplicate. Tested: SQS outage, relay crash (re-armed item → duplicate delivered, counted once).
> - **Usage transitions** (bytes = actual sizes; "renditions" = the WebP files produced, two for sources ≥ 1200 px wide, fewer for smaller sources because nothing is upscaled):
>
>   | Transition | pendingBytes | storedBytes | assetCount |
>   |---|---|---|---|
>   | upload URL issued (`awaiting_upload`) | — | — | — |
>   | confirm → `pending` | + source | — | — |
>   | claim / release / retry (lease) | — | — | — |
>   | `processing` → `ready` | − source | + source + renditions | + 1 |
>   | `processing` → `rejected` (validation, missing source, `processing_failed` after 3 attempts) | − source | — | — |
>   | delete `ready` | — | − stored | − 1 |
>   | delete `rejected` / `awaiting_upload` | — | — | — |
>
>   Each row commits only with the asset's version-guarded transition, so repeated confirms, duplicate messages, expired-lease takeovers and concurrent uploads can't apply it twice. Tested, including a crashed worker, a live lease and exhausted attempts.
> - **Reconciliation safety:** objects are deleted only if no asset expects them **and** they are older than `OrphanGraceHours` (48 h); in-flight uploads and renditions are seconds or minutes old. Counter repair commits only if `rev` didn't change since it was read (the asset list is read after the counters). Tested: an unconfirmed upload and a half-processed asset are reported but not deleted.
> - **Tenant deletion:** users of a `pending_deletion`/`deleting` tenant are read-only (API status cache ≤ 60 s), the consumer drops messages for non-active tenants, and purges start after a 30-minute quiet period. DynamoDB writes after a purge fail (every asset change requires the item; the usage counter only changes inside such transactions). Tested: late commit and late messages recreate nothing; a deleting tenant's message is dropped before any write.
> - **Not guaranteed yet (pre-production; see progress.md):** (1) no safety-net reconciler re-enqueues assets stuck in `pending`/`processing` after their message reached the DLQ or was dropped while the tenant was not active (ADR-18 §7); (2) the presigned URL stays valid for 15 minutes after confirmation, so the source can be overwritten after it was measured (counted size ≠ processed file) and each overwrite leaves an uncounted non-current version; (3) DynamoDB TTL is not enabled on `ttl` (local provisioner; Terraform not written), so abandoned `awaiting_upload` items and sent `OUTBOX` items don't expire, and unconfirmed S3 objects are removed only by reconciliation, which isn't scheduled; (4) the handler relies on the consumer's tenant gate and doesn't re-check tenant status before each write (ADR-18 §8); S3 writes are unconditional, so a handler running past the quiet period could leave renditions after a purge, and reconciliation repair could recreate the usage item for a deleted tenant; (5) reconciliation counts non-current versions in `ObjectBytes`, so it reports a mismatch after any overwrite (false positive); (6) `OrphanGraceHours` has no lower bound.

## 4. Tenant isolation in keys
- All tenant-owned partition keys start with `T#{tenantId}`. The exceptions are `QR#` and `ROUTE#`, which are **public lookup entries** containing no sensitive data, and are only writable by the Publishing module's role.
- The repository layer never accepts a raw PK from callers. It builds keys from `ITenantContext.TenantId`.
- `QR#` and `ROUTE#` items still carry `TENANT_PK`, so tenant enumeration and deletion find them (§7).
- Defense in depth: IAM session policies scoped with `dynamodb:LeadingKeys` matching **exactly** `T#{tenantId}` **or** `T#{tenantId}#*` for tenant-scoped operations (doc 09 §4.3). *Corrected in 0.2:* the Rev 0.1 pattern `T#{tenantId}*` had no separator boundary. Fixed-length UUID tenant IDs make a prefix collision impossible in practice, but the pattern should be exact anyway.

## 5. What DynamoDB does poorly here
| Need | Problem | Approach |
|------|---------|----------|
| C9 Item text search, filters by allergen/price/"no image" | No secondary text search | **MVP-1, name search (implemented 2026-12-08, product owner):** `GET /api/catalog/items?status=…&q=…&limit=…&cursor=…`. The same tenant-scoped GSI1 **Query** as C3 (no Scan, no new index, no stored search field, no backfill); the API folds `q` and every language's name with the F6 normalizer (`NameNormalizer.Fold`: F6 without the 100-character truncation) and keeps names containing it. Reads in name order until `limit` matches or **1,000 examined items per request**; the cursor is the GSI1 key of the last examined item (matching or not) plus a hash of the folded text, so it only continues the same tenant, status and normalized search; anything else is 400. A capped page may hold fewer matches than `limit`, or none, and still carry a cursor; no cursor = the end of the catalog. Names only; descriptions are not searched in MVP-1. Without `q` (or blank after folding) the list behaves as before. Cost [D]: one search reads the tenant's status partition up to the cap; fine for the expected catalog size (~100 items, M8 still open). Filters by allergen/price/"no image" not built. Later (T4): OpenSearch Serverless fed by outbox events **(added cost)**, only by a new decision. |
| Cross-tenant platform reporting | Scans are expensive | DynamoDB export to S3 (incremental) → Athena. |
| Ad-hoc "where is this modifier used" | Needs another GSI | Add GSI when confirmed; GSIs can be added online. |

## 6. Open design questions that affect keys
1. **Expected item count per tenant?** Still open (M8). Affects §3.1 partition strategy and search (T4).
2. ~~Languages per item~~ — **Resolved (U5):** default + up to 4 languages, embedded maps. Split into `ITEM#{id}#L#{lang}` items only if this limit is raised.
3. ~~Item reuse across menus~~ — **Resolved (U3):** yes; the catalog + placement model stays.
4. ~~Price per location~~ — **Phase 2 (U3).** Would add per-location price maps or per-location snapshots.
5. **Draft edit history / undo beyond published versions?** Not in MVP-1. Would need an event log (outbox → S3).

## 7. Tenant data enumeration, export and deletion (ADR-09, accepted 2026-12-02)

### 7.1 Problem (Rev 0.1 flaw)
A DynamoDB `Query` matches **exactly one partition key value**, and partition keys can't be matched with `begins_with`. `Query(PK = "T#t")` returns only the tenant root partition. It can't return items under `T#t#M#m`, `T#t#L#l` or `T#t#OUTBOX`, or the tenant's `QR#`/`ROUTE#` items. Deriving child keys from parent items fails with orphaned children, IDs owned elsewhere (locations live in PostgreSQL) and items in other tables.

### 7.2 TenantIndex on every module table

| Attribute | Value | Present on |
|-----------|-------|-----------|
| `TENANT_PK` | `T#{tenantId}` | Every tenant-owned item in every table (catalog, media, menus, publishing; ai in phase 2), including `QR#`, `ROUTE#`, `OUTBOX`, `INBOX#`, job state items |
| `TENANT_SK` | `{PK}|{SK}` | Same items |

GSI `TenantIndex`: partition key `TENANT_PK`, sort key `TENANT_SK`, projection **KEYS_ONLY**. A GSI projection always includes the table's `PK` and `SK`, so `DeleteItem` needs nothing more. QR codes and route slugs are parsed from `PK` to delete their S3 files.

Guarantees:
- **Write path (TI-1, TI-2):** `DynamoItemWriter` sets both attributes on every Put and, with `if_not_exists`, on every Update, including transaction and batch members. No accidental upserts. An architecture test forbids SDK writes elsewhere (principles 10–11).
- **Coverage (TI-3):** after the integration suite, every local table is scanned. Any item without `TENANT_*` that isn't on the explicit platform-item allow-list fails the build. The monthly orphan audit (§7.4) also counts untagged items in AWS.
- **Collision safety (TI-7, X-6):** `TENANT_SK` is unique by construction, because `|` can't occur in table keys (principle 12). Uniqueness isn't required by the GSI anyway: GSI keys may repeat, and pagination keys include the table keys.

| Benefit | Cost |
|---------|------|
| Complete and uniform enumeration | One extra small index write per item write |
| Unaffected by orphans and partial failures | Eventually consistent index → verification passes |
| Same mechanism for export | One GSI partition per tenant → pace bulk writes (principle 14) |

Rejected alternatives: deriving children from parents; partition registry items; table scans (only for the audit); a table per tenant.

### 7.3 Deletion procedure

```mermaid
sequenceDiagram
  participant T as Tenancy (PostgreSQL)
  participant P as Publishing
  participant W as Purge worker (per module)
  participant D as DynamoDB (TenantIndex)
  participant S as S3 / CloudFront
  participant I as Identity provider
  T->>T: status = pending_deletion (grace 30 days, provisional)
  T->>P: TenantDeletionScheduled (outbox)
  P->>P: takedown: mark manifests dirty (D5-13)
  P->>S: "unavailable" manifests + invalidate
  T->>T: grace ends: status = deleting, job + module rows
  T->>T: quiet period (>= 30 min)
  W->>T: receive SQS task, claim module row (conditional update + lease)
  W->>D: Query TenantIndex (Publishing: QR#/ROUTE# first)
  W->>S: delete QR/route files + invalidate
  loop until a pass finds nothing
    W->>D: page → BatchWriteItem deletes (retry, backoff)
    W->>T: checkpoint (optimization)
  end
  W->>S: delete all object versions + delete markers
  W->>T: verify after 30 min and 24 h → module done
  W->>I: delete identities without other memberships (identity module)
  T->>T: supervisor: all modules done → finalize, tenant = deleted
```

1. **Schedule.** Owner requests deletion → tenant `pending_deletion`. Grace period **30 days (provisional, pending legal review)**, cancellable. `TenantDeletionScheduled` (the status event) → the Publishing takedown handler marks every location dirty (D5-13) → "unavailable" manifests (invalidated). The API rejects writes (`ITenantContext` status gate, cache ≤ 60 s). Cancellation returns the business to `active`, or to `suspended` if a suspension is set (D8-4).
2. **Start.** When the grace period ends, Tenancy sets `deleting` and creates `tenant_deletion_jobs` + one `tenant_deletion_module_status` row per module (doc 08 §4.1). Every worker checks tenant status before each write; SQS handlers skip jobs and events for non-active tenants; projection builders write nothing (TI-6), end the jobs that waited for a manifest (`tenant_deleted`) and remove a file a late builder wrote (D5-19, doc 04 §4.1).
3. **Quiet period ≥ 30 min** (longer than any job lease plus the status cache TTL) before purging starts. In-flight publish commits end within the fence's hold bound (≤ 15 s), and none can start once the tenant isn't active (D5-13).
4. **Module purge** (the supervisor enqueues one `tenancy` SQS task per module through the outbox; the receiving worker claims the module row with a conditional update and a lease; idempotent and resumable):
   1. **Publishing first:** list `QR#`/`ROUTE#` items via the TenantIndex, delete their S3 files and invalidate those paths, then the items.
   2. For each table, a **pass**: page through `Query(TenantIndex, TENANT_PK = T#t)`. For each page, `BatchWriteItem` deletes (≤ 25, keys de-duplicated). Retry `UnprocessedItems` **and** throttling exceptions with exponential backoff + jitter; after 8 attempts the pass fails and the module row → `failed`. `LastEvaluatedKey` is stored as a **checkpoint only as an optimization**: on resume, the current pass restarts, which is safe because deletes are idempotent (TI-9).
   3. A pass that finds nothing ends the loop. **Verification passes** run 30 min later and again 24 h later (`verify_after`); anything found restarts the loop. Only then → `done`.
   4. **S3 (TI-11):** `ListObjectVersions` on `t/{tenantId}/` (media bucket), `data/t/{tenantId}/` (public-data bucket) and `t/{tenantId}/` (exports bucket) → `DeleteObjects` for every version **and delete marker** → a verification listing must be empty. A lifecycle rule expiring non-current versions is the backstop.
   5. **Identity module (TI-12):** remove the tenant's memberships; delete the user row and the IdP identity (Keycloak/Cognito) only if no other memberships remain.
5. **Supervisor (TI-10, every 15 min):** expired leases become reclaimable; `failed` rows retry with backoff and alarm after 3 failures. When every module is `done`: delete the remaining tenant rows in PostgreSQL (settings, locations, flags, audit events per doc 08 §6), keep the minimal deletion record, set `deleted` with the names removed and the web address retired, and write a platform audit event. Built in slice 8b; delays and details: doc 13 §1k.
6. **Not deleted immediately (documented in the privacy policy):** PITR/backups (≤ 35 days), application logs (30 days), CDN copies (TTL ≤ 5 min; QR/route paths invalidated), sub-processor copies per their terms. Orphan-audit exports are deleted right after the audit.
7. **No Streams in MVP-1 (TI-5):** purge deletes produce no downstream events. If Streams are introduced later, their consumers must ignore `REMOVE` records for non-active tenants and for TTL deletions.

Permissions: purging runs under a dedicated purge-worker role (TenantIndex query, delete items, S3 version deletes, IdP admin). The API role can't query the TenantIndex (doc 09 §4.3).

### 7.4 Export and orphan audit
- **Export:** TenantIndex enumeration + `BatchGetItem` (or direct partition queries) → one ZIP with JSON and the original photos (D8-2; CSV is flex scope) in `t/{tenantId}/exports/` → presigned link valid 24 h; object deleted after 7 days. Built in slice 8c: each module registers an `ITenantDataExport` next to its purge and lists every kind of item as exported or internal; an unlisted kind is exported under `other`. Details: doc 13 §1k.
- **Monthly orphan audit:** DynamoDB export to S3 → Athena: `TENANT_PK` values without an active or pending tenant in PostgreSQL, plus untagged items → alarm. The export files themselves expire within 7 days.

### 7.5 Required tests (protected, doc 10 §12.2)
Coverage scan; deletion end-to-end with two tenants (the other tenant intact); worker killed at each purge step; publish and media jobs in flight during purge; a multi-tenant user; S3 versions and delete markers; supervisor recovery; simulated index lag.
