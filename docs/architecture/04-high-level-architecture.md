# 04 — High-Level Architecture

Tags: [S] stated · [D] derived · [A] assumption · [R] recommendation
**Revision 0.3 (DRAFT, pending approval — doc 13):** market packs and `me-central-1` (draft 2026-11-21); two hostnames (§3); background jobs on Amazon SQS via a transactional outbox relay, no Streams (ADR-18, accepted 2026-11-21); publish flow rewritten with the per-menu lock, tenant guard, MANIFEST lease, UNPUBLISH, full-state rollback and cache table (§4.1); QR edge check (§4.2); sold-out overlay and AI in phase 2 (§4.3–4.4); region `me-central-1` proposed (week-1 feasibility/service verification only; region decision before the pilot environment) (§5.1); public-app amendments (§6.2); BFF (§6.5).
Revision 0.2: fully static public path (§3, §4.2); authoritative publication pointer, publish state machine and failure handling (§4.1); public app hosting resolved, static prerendering vs. dynamic SSR (§6.2); .NET 10; production topology vs. learning environment (§5).

---

## 1. Architectural drivers

| Driver | Consequence |
|--------|-------------|
| Customer menu views far outnumber admin edits, and they arrive in meal-time spikes | **Separate the read path from the write path.** Customers read static snapshots from the CDN, not from the API. |
| Multi-tenant, many small tenants | Shared (pooled) infrastructure with logical isolation. Cost per tenant must be near zero when idle. |
| Primarily one developer (Rev 0.2) and a 12-week learning horizon | **Modular monolith**: one deployable, strict internal module boundaries. No microservices. Local-first development. |
| Technology choices given [S] | Angular, ASP.NET Core, DynamoDB, PostgreSQL, S3, Terraform, Claude API. |
| AI calls are slow (seconds) and cost money | AI runs **asynchronously** in a background worker, with quotas. |

## 2. Context (C4 level 1)

```mermaid
flowchart LR
  guest([Guest / Customer<br/>mobile browser])
  staff([Tenant users<br/>Owner/Admin/Editor/Staff])
  padmin([Platform admin / support])
  ms[[MenuX]]
  claude[(Anthropic Claude API)]
  psp[(Payment provider<br/>if in scope)]
  email[(Email: Amazon SES)]
  guest -->|scan QR, view menu, order*| ms
  staff -->|manage menus, publish| ms
  padmin -->|operate platform| ms
  ms -->|AI jobs| claude
  ms -->|checkout, refunds*| psp
  psp -->|webhooks*| ms
  ms -->|transactional email| email
```
\* future; out of MVP-1 (Rev 0.2).

## 3. Containers (C4 level 2)

```mermaid
flowchart TB
  subgraph Edge
    R53[Route 53]
    WAF[AWS WAF]
    CFP[CloudFront: public menu host<br/>no cookies]
    CFA[CloudFront: admin app host<br/>BFF session cookie]
  end

  subgraph Frontends["Static frontends (S3 origin)"]
    ADMIN[Admin Portal<br/>Angular SPA]
    PUB[Public Menu App<br/>Angular static build: prerendered shell<br/>+ client-side data, no SSR server]
  end

  subgraph Compute["VPC — private subnets"]
    ALB[Application Load Balancer]
    API[API service<br/>ASP.NET Core modular monolith<br/>ECS Fargate]
    WRK[Worker service<br/>same codebase, worker entry point<br/>ECS Fargate]
  end

  subgraph Data
    DDB[(DynamoDB<br/>catalog, menus, publishing)]
    PG[(RDS PostgreSQL Multi-AZ<br/>tenancy, identity links,<br/>billing, orders*)]
    S3M[(S3 media<br/>uploads → processed)]
    S3P[(S3 public data<br/>snapshots, manifests,<br/>QR and route files)]
  end

  COG[Amazon Cognito<br/>user pools]
  SM[Secrets Manager / KMS]
  OBS[CloudWatch + OpenTelemetry<br/>X-Ray or vendor APM]
  CLAUDE[(Claude API<br/>phase 2)]

  R53 --> CFP
  R53 --> CFA
  WAF --- CFP
  WAF --- CFA
  CFA -->|app host: SPA| ADMIN
  CFA -->|app host: /api/*, /bff/*| ALB
  CFP -->|menu host: /q/*, /m/* rewritten to shell| PUB
  CFP -->|menu host: /data/*| S3P
  CFP -->|menu host: /media/*| S3M
  ALB --> API
  API --> DDB
  API --> PG
  API --> S3M
  WRK -.->|state + outbox relay| DDB
  WRK <-.->|send / receive jobs| SQ[(Amazon SQS queues + DLQs)]
  WRK -.->|polls job and outbox rows| PG
  WRK --> DDB
  WRK --> PG
  WRK --> S3M
  WRK --> S3P
  WRK --> CLAUDE
  WRK -->|invalidate on revoke, rename, suspension| CFP
  API --> COG
  API --> SM
```

### 3.1 Container responsibilities

| Container | Responsibility | Tech |
|-----------|---------------|------|
| **Admin Portal** | Tenant back-office: catalogue, menus, locations, publish, QR, users (AI review in phase 2). | Angular (active/LTS major, verified at environment preparation, doc 10 §3), standalone components, signals; static CSR SPA on the **admin app hostname**, signed in through the BFF session. |
| **Public Menu App** | Customer-facing menu (cart/order* later). | Angular **static build**: prerendered app shell + client-side rendering of CDN JSON; runtime UI dictionaries; strict bundle budget; on the **public menu hostname** (no cookies). No SSR server. See §6.2. |
| **API service** | Admin commands/queries and **BFF endpoints** (OIDC login/logout, session). **No public endpoints in MVP-1.** | ASP.NET Core on **.NET 10 LTS** (ADR-01), on ECS Fargate behind ALB, reached via the admin app hostname. |
| **Worker service** | Publish jobs, manifest builds, QR/route projections, reconciler, media processing, outbox dispatch, tenant purge and supervisor (AI jobs in phase 2). | Same solution, separate host (`Worker` entry point) running **SQS consumers** (long polling), the **outbox relay** and the reconciler; leases guard against duplicate deliveries (ADR-18). |
| **DynamoDB** | Tables `catalog`, `media`, `menus`, `publishing` (`ai` in phase 2). | On-demand, PITR, KMS; `TenantIndex` + sparse `WorkIndex` (outbox relay and reconciler lookups only) on every table; **no Streams** in MVP-1. |
| **PostgreSQL** | Tenants, memberships, locations, audit, deletion tracking, outbox (billing, orders*, payments* later). | RDS PostgreSQL (or Aurora PostgreSQL Serverless v2, see §6.4). |
| **S3** | Media (raw + processed); public data projections (snapshots, manifests, QR/route files); app bundles; QR print assets; exports. | Separate buckets; block public access; CloudFront Origin Access Control only; tenant-prefixed keys and versioning (doc 09 §4.4). |
| **Cognito** | Authentication for tenant users and platform staff (separate user pools); Keycloak realms locally. | Used only through the BFF (server-side OIDC code flow + PKCE); MFA for Owner/Admin. |

\* future; out of MVP-1.

## 4. Key runtime flows

### 4.1 Publish flow and the authoritative publication pointer (ADR-10 accepted 2026-12-09)

#### Single source of truth
The **authoritative record** of what is live is the Publishing table item `T#{t}#M#{m} / CURRENT` (the menu publication pointer). The location index items `T#{t}#L#{l} / PUB#{m}` are part of the same authoritative state and are **only written in the same transaction**. Key design: doc 07 §3.3.

Supporting items (all in the Publishing table):

| Item | Purpose |
|------|---------|
| `T#{t}#M#{m} / ACTIVEJOB` | Per-menu lock: at most one non-terminal PUBLISH, ROLLBACK or UNPUBLISH job per menu (PUB-1, PUB-3) |
| `T#{t}#M#{m} / JOB#{ulid}` | Job record, state machine below |
| `T#{t}#M#{m} / ARCHIVEGUARD` | The newest draft version for which an archive was allowed; closes the race between archiving and a publish or rollback request (D6-6, below) |
| `T#{t}#M#{m} / VER#{n}` | Immutable history with the **full published state**: snapshotKey, locationIds, schedule (PUB-7) |
| `T#{t}#L#{l} / MANIFEST` | Per-location projection state: `dirtyVersion`, `builtVersion`, build lease (PUB-5) |

Everything public is a **derived projection**, rebuilt from the authoritative state and never read to make decisions:

| Projection | Where | Rebuilt by |
|------------|-------|-----------|
| Location manifest (live menus, schedules, snapshot URLs, tenant/location status) | S3 `data/t/{t}/locations/{l}/manifest.json` | Manifest builder, under the `MANIFEST` lease |
| QR and route files | S3 `data/qr/{code}.json`, `data/routes/{tenantSlug}/{locationSlug}.json` | Projection builder (pending flag on the `QR#`/`ROUTE#` item) |
| "Last published"/"Live" in the admin UI | Menus header `lastPublishedInfo` | `MenuPublicationCommitted` / `MenuLive` events |
| Edge caches | CloudFront | TTLs (cache table below) |

`CURRENT` fields: `status` (LIVE/UNPUBLISHED), `publishNumber`, `snapshotKey`, `checksum`, `sourceDraftVersion`, `liveDraftVersion`, `locationIds`, `schedule`, `publishedAt/By`, `pointerRevision`, `rolledBackTo?`. Location assignment and schedules are part of the draft; changes take effect at the next publish.

#### Job types and state machine
Types: **PUBLISH** (build from the draft), **ROLLBACK** (restore `VER#k`), **UNPUBLISH** (take the menu offline; required before archiving or deleting a live menu).

```mermaid
stateDiagram-v2
  [*] --> REQUESTED: tx Put ACTIVEJOB + Put JOB (409 if another job is active)
  REQUESTED --> BUILDING: worker receives SQS message, claims with lease
  BUILDING --> BUILDING: lease expired, reclaimed (attempt + 1)
  BUILDING --> SUPERSEDED: draft changed after request (lock released)
  BUILDING --> FAILED: validation, tenant not active or unverified, or attempts exhausted (lock released)
  BUILDING --> UNCHANGED: snapshot, locations and schedule equal CURRENT (no VER#, lock released; D5-10)
  BUILDING --> COMMITTED: guarded commit under the tenant-status lock (lock released)
  COMMITTED --> COMMITTED: commit event marks locations dirty (D5-9), waiting for manifests
  COMMITTED --> LIVE: every affected MANIFEST builtVersion >= awaited version
  COMMITTED --> FAILED: tenant being deleted, no manifest will be built (tenant_deleted, D5-19)
  LIVE --> [*]
  UNCHANGED --> [*]
  SUPERSEDED --> [*]
  FAILED --> [*]
```

#### Steps
1. **Request (API).** Checks: `Idempotency-Key` (D5-11), tenant active **read fresh from PostgreSQL** (D5-7), `menu.publish` permission and location scope over the draft's and the live locations (D5-8). For PUBLISH, read `META.draftVersion` through the Menus contract; `409` if it differs from `expectedDraftVersion`. Then `TransactWriteItems`: Put `ACTIVEJOB` (`attribute_not_exists`) + Put `JOB#{ulid}` (REQUESTED) + Put `OUTBOX` item (`PublishJobRequested`). If `ACTIVEJOB` exists: the same request (type, draftVersion, target version, expected revision) → return its job (idempotent double click); otherwise `409 Publishing in progress`. Two more checks in the same transaction (slice 6a): PUBLISH and ROLLBACK that no archive closed this draft version (`ARCHIVEGUARD`); ROLLBACK and UNPUBLISH that `CURRENT.pointerRevision` is still the revision the member saw.
2. **Dispatch (SQS, ADR-18).** The outbox relay sends the job message to the `publishing` queue. A worker receives it, loads the job and claims it (`REQUESTED`, or `BUILDING` with an expired lease). Duplicates are harmless: the claim is conditional. A crash before the claim means the message reappears after the visibility timeout; the reconciler re-enqueues jobs that stop progressing. No Streams or Pipes.
3. **Claim.** Conditional update (`status = REQUESTED`, or `BUILDING AND leaseUntil < :now`) → BUILDING, `leaseOwner` (worker name, diagnostics only), **`leaseToken` = a new random value for this claim** (D5-18), `leaseUntil = now + 5 min`, `attempt + 1`, `expectedRevision` = current `CURRENT.pointerRevision` (PUBLISH; a ROLLBACK or UNPUBLISH keeps the revision of its request, D6-1). Heartbeat extends the lease if work runs past half of it, with the condition `leaseToken = :mine AND leaseUntil > :now`. **Every later job write — renewal, `sourceChangeSeq`, SUPERSEDED/FAILED, the commit and the UNCHANGED transaction — is conditional on `leaseToken = :mine`**, so a worker whose lease expired and was taken over can never commit. After 5 attempts → FAILED + alarm.
4. **Build (PUBLISH only).** Read `META.draftVersion` (v1, consistent) → read the menu header and query the whole menu partition (all pages, consistent); **take `sourceChangeSeq` = the header's `changeSeq` from this read** → read META again (v2). `sourceChangeSeq` is read **before any catalog data** and stored on the job (D5-2). Every draft write, including header edits, increments META in the same transaction (PUB-4), so v1 = v2 proves a consistent snapshot. If v1 ≠ v2, retry the read (up to 3 times). If v1 ≠ the job's `draftVersion` → **SUPERSEDED**. `BatchGetItem` the referenced catalog items; a missing or archived item, a missing price, an unprocessed image or more than 90 locations → **FAILED** with a validation list. Serialize deterministically (sorted keys) → SHA-256.
5. **Store snapshot.** `PUT data/t/{t}/snapshots/{sha256}.json` with `If-None-Match: *`; `412` = already exists = success. Where conditional writes aren't supported, HEAD + PUT is safe for content-addressed objects (PUB-13).
   **ROLLBACK and UNPUBLISH skip steps 4 and 5 (slice 6a).** Both first compare `CURRENT.pointerRevision` with the job's `expectedRevision`; different → **FAILED** `publication_changed`, also when only the commit notices it (no second try: the member decided about another state). ROLLBACK reads `VER#k` and its snapshot file and compares the SHA-256; gone or damaged → **FAILED** `version_unavailable`. **Directly before the commit** it checks that every photo file of the snapshot still exists (`IMediaApi`); otherwise **FAILED** `image_unavailable`, one error per item with the item's name from the snapshot (D6-4). Nothing is uploaded: the new version refers to the same content-addressed file. Neither job reads or changes the draft.
6. **Commit (one `TransactWriteItems`, Publishing table):**
   1. *(removed 2026-12-11, D5-13: the `TENANTGUARD` check; the tenant fence below replaces it)*
   2. Update `CURRENT` — PUBLISH: new snapshot, locations, schedule, `liveDraftVersion = draftVersion`; ROLLBACK: values from `VER#k`, `liveDraftVersion = VER#k.sourceDraftVersion`, `rolledBackTo = k`; UNPUBLISH: `status = UNPUBLISHED`, `locationIds = []`, no `schedule`; the snapshot fields keep describing the last live content. Always `publishNumber = n` and `pointerRevision + 1`. Condition: `attribute_not_exists(PK) OR pointerRevision = :expectedRevision`.
   3. Put `VER#{n}` (`attribute_not_exists`) with the full published state, including `sourceChangeSeq` (not for UNPUBLISH)
   4. Put/Delete `PUB#{m}` for each location added or removed
   5. Update the job → COMMITTED with `affectedLocations` (condition `status = BUILDING AND leaseToken = :mine`)
   6. Delete `ACTIVEJOB` (condition `jobId = :job`)
   7. Put outbox event `MenuPublicationCommitted` (type, menuId, jobId, publishNumber, `pointerRevision` = the new revision (D5-15), `sourceChangeSeq` for PUBLISH)

   **Tenant fence (D5-7, D5-13):** the transaction runs through `TenantFencedCommit` → `RunWhileTenantActiveAsync` (PostgreSQL `FOR SHARE` on the tenant row, held only for this call, at most 15 s). The commit call itself must be bounded at ≤ 10 s (SDK timeout × attempts + backoff). Outcomes: not active → FAILED `tenant_not_active`; unverified → retry, then FAILED `tenant_status_unverified`; **`CommittedLockLost`** → handled like a successful commit (re-read the job: "COMMITTED by me" = success) **plus** a tenant status re-check request; lock lost and the commit threw → uncertain outcome (D5-11 handling) plus the re-check. If the re-check couldn't be written, the committed job is marked and a new message retries it (takedown step 6). **UNCHANGED (D5-10):** if the snapshot hash, locations and schedule equal `CURRENT`, a smaller transaction instead sets the job to UNCHANGED, deletes `ACTIVEJOB` and writes the outbox event `MenuPublishUnchanged` (with `sourceChangeSeq` and the verified `pointerRevision`, D5-15), with a `ConditionCheck` that `CURRENT.pointerRevision` is still the expected one.

   That's 5 fixed actions (4 for UNPUBLISH) plus one per old or new location, within DynamoDB's 100-action limit; the **90-locations-per-menu** limit (F4) stays. The revision condition can't fail under the lock except through a defect: retry once, then FAILED + alarm. SUPERSEDED and FAILED transitions also release the lock in the same write.
7. **Project.** *Approved 2026-12-09 (D5-9):* the Publishing handler for the commit's own `MenuPublicationCommitted` event marks each affected location's `MANIFEST` dirty (`ADD dirtyVersion 1`, `SET dirty = true`, the job added to `waitingJobs`) with a `ManifestDirty` outbox record and records `awaitVersions` on the job; the job stays COMMITTED. A duplicate event only adds another rebuild, or only a LIVE check once `awaitVersions` is stored. Manifest builders receive the message from the `publishing` queue and claim the dirty `MANIFEST` item with a **build lease** (one builder per location), read the authoritative state (`Query PUB#` → consistent `BatchGetItem` of `CURRENT`; location and tenant status), write the manifest (`Cache-Control: max-age=30`), then clear: `SET builtVersion = :v, dirty = false REMOVE GSI2PK, GSI2SK, waitingJobs` with condition `dirtyVersion = :v AND buildLeaseOwner = :me`, and in the same transaction a LIVE check for the jobs that were waiting (D5-19). **If the clear fails, the location is rebuilt** (by the owner itself, or after LOST), so a stale write always gets rebuilt (convergence). When every affected location's `builtVersion` ≥ its awaited version, the job becomes **LIVE** and `MenuLive` is emitted; details under "From COMMITTED to LIVE" below. Guests see the change within ~30 s (TTL).

#### Week-5 implementation decisions (product owner, 2026-12-09; doc 13 §1h D5-7…D5-11)

**Publishing API (week 5).** All under `/api/menus/{menuId}`; tenant from the membership, never the payload.

| Endpoint | Rules | Responses |
|---|---|---|
| `POST /publish` — header `Idempotency-Key` (required; 8–64 characters `[A-Za-z0-9_-]`, a UUID from the UI per click), body `{ "expectedDraftVersion": n }` | `menu.publish`; location scope over the draft's and the live locations (D5-8); tenant status and membership read fresh | `202` new job · `200` existing job (same key and request, or same draft version while active) — body `{ jobId, type, status, draftVersion }` · `400` key missing or malformed · `403` permission, scope or tenant not active · `404` menu · `409 version_conflict` (`currentVersion`) · `409 publishing_in_progress` (`jobId` of the other job) · `422 idempotency_key_reused` · `503 tenant_status_unavailable` |
| `POST /rollback` (slice 6a) — header `Idempotency-Key`, body `{ "publishNumber": k, "expectedPointerRevision": r }` | `menu.publish`; location scope over the **live** locations and those of **version k** (D6-2) | as `/publish`, and `404 version_not_found` · `409 publication_changed` (`currentPointerRevision`) · `409 version_already_live` · `409 menu_being_archived` |
| `POST /unpublish` (slice 6a) — header `Idempotency-Key`, body `{ "expectedPointerRevision": r }` | `menu.publish`; location scope over the live locations; also for a menu that is archived | as `/publish`, and `409 publication_changed` · `409 menu_not_live` |
| `GET /publication` | any member who can read the menu | `{ status: NOT_PUBLISHED / LIVE / UNPUBLISHED, publishNumber, publishedAt, publishedBy, sourceDraftVersion, locationIds, activeJobId?, pointerRevision, rolledBackTo? }` |
| `GET /publish-jobs/{jobId}` | same | `{ jobId, type, status, draftVersion, publishNumber?, errors?: [{ code, itemId?, locationId?, message }], createdAt, updatedAt }` |
| `GET /versions?cursor=` | same | `{ versions: [{ publishNumber, sourceDraftVersion, locationIds, itemCount, publishedAt, publishedBy, rolledBackTo? }], nextCursor }` |

**Publish request precedence (D5-18; specific to `POST /publish`, separate from D5-8's general order for draft edits):** (1) `menu.publish` permission → `403`; (2) `Idempotency-Key` missing or malformed → `400`; (3) **idempotent replay** — the key exists and hasn't expired: same user and request hash → `200` with its job (any state), otherwise `422 idempotency_key_reused`; (4) menu not found (or another tenant's) → `404`; (5) location scope over the draft's **and** the live (`CURRENT`) locations → `403`, then tenant active, read fresh → `403` (`503 tenant_status_unavailable` if it can't be read); [D] an archived menu → `400` (archived menus are read-only until restored, and a live menu must be unpublished before it is archived; slice 5c); (6) `expectedDraftVersion` ≠ current → `409 version_conflict`; (7) another job active → `409 publishing_in_progress`, except the same type and draft version → `200` with that job (joined key stored). Replay comes before `404` so a retried click still gets its job. Every refusal has no side effects.

**Rollback and unpublish requests (slice 6a; D6-1…D6-3)** share this order, the lock and the idempotency rules. What differs: (4) ROLLBACK: the version doesn't exist → `404 version_not_found`; (5) the scope is the live locations, for ROLLBACK also those of version *k* (a version without locations is tenant-wide, D5-8), never the draft's; an archived menu → `400` for ROLLBACK only; (6) `expectedPointerRevision` ≠ current → `409 publication_changed`; UNPUBLISH of a menu that isn't live → `409 menu_not_live`; ROLLBACK to the live version → `409 version_already_live`, [D] also when another version has the same content, schedule and locations as the live one; (7) the same request joins the active job, every other one gets `409 publishing_in_progress`. A rollback of an offline menu puts it online again.

**Archiving (D6-6; slice 6a).** A live menu, or one with an active job, can't be archived: `409 menu_live` or `409 publishing_in_progress`, after the `draftVersion` check. The menu's status is in the Menus table and `CURRENT`/`ACTIVEJOB` are in the Publishing table, so one transaction can't cover both. Menus therefore asks `IMenuPublicationApi.TryCloseForArchiveAsync(menuId, draftVersion)` directly before its own write. Publishing answers in one transaction: `CURRENT` isn't LIVE + `ACTIVEJOB` doesn't exist + `ARCHIVEGUARD.closedDraftVersion = draftVersion` (it only grows). Publish and rollback requests check in their transaction that `closedDraftVersion` is lower than the draft version they read. So whichever transaction comes first wins: a request before it → the archive is refused; after it → the request is refused (`409 menu_being_archived`). The archive itself, a restore and every edit raise the draft version, which opens the menu again without any clean-up. [D] If the API dies between the two writes, the menu stays an unarchived draft that can't be published or rolled back until it is archived again or changed; the message says so. UNPUBLISH is never blocked, so a menu archived while live (possible before 6a) can still be taken offline.

Job statuses: REQUESTED, BUILDING, COMMITTED, LIVE, UNCHANGED, SUPERSEDED, FAILED. Error codes: `item_missing`, `item_archived`, `price_missing`, `image_unavailable` (deleted, rejected or not ready; names the item and asks to replace or remove the image), `too_many_locations`, `snapshot_too_large` (D5-18), `tenant_not_active`, `tenant_status_unverified`, `attempts_exhausted`, [D] `publication_changed` (`CURRENT` moved during the job: PUBLISH twice, slice 5c; ROLLBACK and UNPUBLISH once, slice 6a), [D] `version_unavailable` (ROLLBACK: the stored content is gone or damaged; slice 6a), [D] `tenant_deleted` (committed, but the tenant is being deleted before its manifests were rebuilt; slice 5d, D5-19). [D] `too_many_locations` also when the old and new locations together don't fit one commit transaction (5 fixed items + one `PUB#` per location, ≤ 100).

**Worker handling (slice 5c).** The job handler runs for **any tenant status** and checks the status itself, so a job of a suspended tenant ends FAILED `tenant_not_active` instead of being dropped with the menu locked. A delivery while another claim's lease is valid is **retried, never acknowledged** (the job has one message); a crashed worker's message returns after the visibility timeout (= the lease) and the next claim takes over. Known transient faults give the lease back (conditional on `leaseToken`) so the retry claims at once. After a commit whose lock was lost and whose re-check couldn't be written, the job is marked `recheckPending` and, in the same transaction, a new job message is enqueued that retries the re-check (takedown step 6); its receive count starts fresh, so this also works when the commit happened on the last attempt (2026-12-18). Until the manifest builder (5d), `ManifestDirty` messages are acknowledged by a placeholder that writes nothing; the `MANIFEST` items stay dirty in the WorkIndex for the builder.

**Idempotency (D5-11).** The request transaction is: Put `ACTIVEJOB` (`attribute_not_exists`), Put `JOB#`, Put `IDEMP#{key}` (condition `attribute_not_exists(PK) OR expiresAt < :now`) holding `{ jobId, userId, draftVersion, requestHash, expiresAt = now + 24 h, ttl }`, Put outbox. If the key exists and is unexpired: same user and request → return its job (any state); otherwise `422`. TTL only removes old items; correctness never depends on it. **Joined job (D5-18):** when a request with a new key is answered `200` with the active job of the same type and draft version, the new key is stored with that job's ID (same conditional put), so a later retry with that key returns the same job, even after it finished. Worker side: conditional claim with a per-claim `leaseToken`; same draft → same hash → same object; commit conditions (`status = BUILDING AND leaseToken = :mine`, `VER#n attribute_not_exists`); after an uncertain commit outcome the worker re-reads the job and treats "COMMITTED by me" as success; a redelivered message for a terminal job is acknowledged and ignored.

**Tenant-status fencing (D5-7, amended by D5-13 on 2026-12-11).** Status changes in `tenancy.tenants` increase `status_version` and write `tenancy.tenant_status_changed` in the same PostgreSQL transaction (trigger; a new tenant starts at 1). Request: fresh read (bypassing the 60-second cache). Commit: `RunWhileTenantActiveAsync` holds `FOR SHARE` on the tenant row **only around the DynamoDB commit call** (lock wait 2 s; never during build, snapshot generation or S3 upload); a concurrent status change waits and lands after the commit. Unreadable status or lock timeout → no commit (fail closed). Manifest builds read tenant and location status fresh. There is **no DynamoDB tenant guard** (D5-13).

Exact boundaries (slice 5a code, `TenancyApi.RunWhileTenantActiveAsync`): `BEGIN` → `set_config(…, true)` for `lock_timeout` 2 s, `idle_in_transaction_session_timeout` 15 s and TCP keepalive (5 s idle, 2 s × 3) → `SELECT … FOR SHARE` → **the action (DynamoDB commit), awaited** → `SELECT status_version` on the **same** session (5 s client timeout) → `ROLLBACK` (read-only; releases the lock). The two systems are independent: a DynamoDB request in flight completes even if the PostgreSQL session ends. If the session ended (terminated, hold limit exceeded, network) the post-action check fails and the fence returns `CompletedLockLost` (or throws `TenantFenceLockLostException` if the action threw). The commit's own outbox event (`MenuPublicationCommitted`) is part of the DynamoDB transaction and exists exactly when the commit does.

**Suspension takedown (D5-13; split by D5-17: steps 1, 2, 5 and 6 with protected tests (1), (3), (5) in slice 5c; the builder output of steps 3–4 with tests (2), (4) in slice 5d; all five pass since 2026-12-18; production publishing stays off until the product owner enables it).** Guarantee: if a tenant is not active, none of its menus stays publicly reachable through a manifest after the takedown, even when a delayed commit lands after the suspension.
1. **Trigger.** Every `tenancy.tenant_status_changed` event — status changes from the trigger and re-check requests (`recheckReason`) — is consumed by a Publishing handler registered for **any** tenant status. No inbox: it only marks state dirty, so delayed, duplicate and out-of-order events are harmless.
2. **Handler.** Reads nothing from the event except the tenant ID; lists the tenant's locations through the Tenancy contract (PostgreSQL, authoritative) and marks each location's `MANIFEST` dirty (P10, with `ManifestDirty`), re-reading the tenant status before each one so that nothing is marked once the tenant is being deleted. Same for reactivation: the rebuild brings menus back.
3. **Builder (D5-9 step 3).** Reads tenant and location status fresh; tenant not active → writes the "unavailable" manifest; stores `builtStatusVersion` (the tenant `status_version` it read) on `MANIFEST` at the clear. Tenant `deleting`/`deleted` → writes nothing, ends the waiting jobs and removes the location's files (see "Tenant deletion" below; doc 07 §7.3). In AWS, manifests of non-active tenants are also invalidated in CloudFront; locally the `max-age=30` bound applies.
4. **Delayed commit after takedown.** The late commit's `MenuPublicationCommitted` marks the affected locations dirty → the builder reads the tenant as not active → "unavailable" again. Even without that rebuild, the existing manifest already says "unavailable" and nothing public points at the new `CURRENT`. Generation fencing (D5-9) stops a builder that read "active" before the suspension from leaving its manifest as the final state.
5. **Reconciler (missed event).** A periodic worker sweep (interval 5 min [A]; logic and on-demand tests in 5c; the scheduled sweep delivered in slice 6c, D5-18, D6-15): for every tenant that is not active or whose status changed in the last 7 days (the trigger also records `status_changed_at`, added in 5c), every location whose `MANIFEST.builtStatusVersion` is missing or older than the tenant's `status_version` is marked dirty, unless it already is. **Failed build (2026-12-19):** for the same tenants, a location that has been dirty for more than 15 min [A] with no valid lease gets a new `ManifestDirty` message, because its own one ended in the DLQ (for example during an S3 outage). One transaction with conditions on `dirty`, the mark time, the lease and `requeuedAt`, so at most one message per location every 15 min; no new generation, the mark time is kept (the 15-min alarm below still fires), not an upsert, nothing for a tenant being deleted. Idempotent; the sweep never writes a manifest itself.
6. **Lock lost during a commit.** `TenantFencedCommit` requests a re-check → step 1. If the re-check can't be written, the committed job is marked `recheckPending` and a new message (same transaction, through the outbox) retries it, whatever the attempt; the reconciler (step 5) is the last line.
7. **Snapshot URLs (D5-14, approved 2026-12-11).** For MVP-1, snapshot files of a suspended tenant stay reachable by anyone who already has their exact URL; the takedown removes access through manifests and QR codes only. Snapshot files are removed by tenant deletion and version retention. Revisit if a suspension must make content unreachable immediately (e.g. legal takedown). **This takedown is not suitable for immediate legal or content takedowns**; those need a separate security decision. MVP-1 implements no CloudFront authorization of snapshot requests and no snapshot deletion on suspension.

**Manifest builds: generation, lease and S3 conditional writes (D5-9, verified 2026-12-10).** Invariant: an older builder never leaves an older manifest as the final served state, even if its lease expires and it resumes late. Correctness never depends on cancelling a builder; stale builders are fenced.

| Step | Operation |
|---|---|
| 1 Claim | `UpdateItem MANIFEST SET buildLeaseOwner = :me, buildLeaseUntil = now + 60 s` [A] with condition `dirty = true AND (attribute_not_exists(buildLeaseUntil) OR buildLeaseUntil < :now)`; `:me` is a **new random value for every claim** (D5-19), so no later claim can be mistaken for an earlier one. Then a consistent read gives `v = dirtyVersion` and the `waitingJobs` of that generation. **No takeover while a valid lease exists:** a failed claim makes the SQS message visible again after the remaining lease time (`dirty = false` → delete the message). The owner renews the lease once 30 s of it have passed (checked before each write attempt and each round) with a condition on `buildLeaseOwner = :me AND buildLeaseUntil > :now`; a failed renewal → LOST. |
| 2 HEAD | `HeadObject manifest.json` → ETag `E`, or absent (`404`). |
| 3 Read | Fresh authoritative state, **after** step 2: `PUB#` + `CURRENT` (consistent reads), tenant and location status from PostgreSQL. |
| 4 Build | Manifest content; the file and the object metadata carry generation `v`. |
| 5 Check | Consistent `GetItem MANIFEST`: still my lease with ≥ 10 s left, else LOST. Reduces wasted work only; **not** the fence. |
| 6 Write (the fence) | `PutObject` with `If-Match: E` (or `If-None-Match: *` when absent). `200` → `E'`. `412` (ETag changed or object exists), `409 ConditionalRequestConflict` (concurrent conditional write), `404` (`If-Match` but the object was deleted) or an unknown outcome (timeout) → consistent lease re-check: still mine → back to step 2 (at most 3 times, then release the lease and leave `dirty = true`; after conflicts enqueue `ManifestDirty`, after S3 errors or timeouts let this message retry with back-off, D5-19); not mine → LOST. **Creating** the file (`If-None-Match: *`) is also refused once the lease has ended: that condition can't tell "never existed" from "purged". |
| 7 Clear | One transaction: `Update MANIFEST SET builtVersion = :v, builtETag = :e, builtStatusVersion, builtAt, dirty = false REMOVE buildLeaseOwner, buildLeaseUntil, GSI2PK, GSI2SK, waitingJobs` with condition `dirtyVersion = :v AND buildLeaseOwner = :me`, and, if jobs were waiting, the outbox message `publishing.live_check` with all of them (D5-19). Unknown outcome → re-read: `builtVersion = v` and `builtETag = E'` means it took effect. OK → delete the message. Failed, still my lease, `dirtyVersion > v` → **the owner rebuilds the newer generation itself** (renew the lease, `v` = new `dirtyVersion`, back to step 2; at most 3 rounds, then release and enqueue). Failed, lease not mine → LOST. |
| LOST | `UpdateItem MANIFEST ADD dirtyVersion :one SET dirty = true` (+ WorkIndex attributes, `ManifestDirty` outbox), with `attribute_exists`: **not an upsert**, so it can't re-create a purged item. **Never** touches `buildLeaseOwner`, `buildLeaseUntil`, `builtVersion`, `builtETag` or `waitingJobs`, so it can't modify a newer builder's state; at worst that builder's clear fails and it rebuilds once more. Guarantees a rebuild after anything a stale builder may have written. |
| Crash | At any step: `dirty` stays `true` (cleared only after a successful write); the lease expires and the redelivered message (or the week-6 reconciler) starts a new build. |

**From COMMITTED to LIVE (slice 5d, D5-19).**
1. **Marking.** For each location in the job's `affectedLocations` (the new ones and those the menu left), one transaction: mark the `MANIFEST` (conditional on the generation read before, retried on a race), add `{menuId}/{jobId}` to its `waitingJobs` set, check that the job is still COMMITTED, and write `ManifestDirty`. The generation this marking produced is the awaited version. It must be exact: a version read later may belong to another marking, whose build wouldn't check this job.
2. **`awaitVersions`** (location → generation) is stored on the job once (`attribute_not_exists`). A crash before that marks everything again on redelivery. Then the handler runs one LIVE check, for builds that finished before step 2.
3. **LIVE check** (`publishing.live_check`, or step 2): consistent reads; every awaited location has `builtVersion ≥` its awaited version → one transaction sets the job LIVE (condition `status = COMMITTED`; leaves the WorkIndex, gets its `ttl`) and writes `MenuLive`. Otherwise nothing: the clear of the location still missing triggers the next check. Duplicates are harmless.
4. **No job is lost.** Jobs are only added to `waitingJobs` by a marking, which changes the generation, so a clear conditional on the generation removes exactly the jobs it read. The check is written with the clear, so a crash can't separate them.
5. **A pending status re-check** (`recheckPending`) is independent of LIVE and is still retried afterwards.

**Tenant deletion (D5-19; doc 07 §7.3).** For a tenant in `deleting` or `deleted`, the commit handler, the LIVE check and the builder end the tenant's COMMITTED jobs as FAILED `tenant_deleted` instead of leaving them waiting. Nothing creates an item any more: these writes only update existing items, without outbox records. The builder writes no manifest and deletes the location's public files in all versions. That also covers a builder that was paused during the purge: its late write finds no `MANIFEST` state at the clear and is removed again. A worker that **crashes** in the moment between such a write and the clear leaves the file only if it started the write while its lease was valid, and the purge starts 30 minutes after the status change (the quiet period), long after any 60 s lease.

**Closed in slice 6c (D6-14, D6-15).** The former open points — stuck locations retried only for recently changed tenants, locations left dirty after a DLQ for every other tenant, and location edits not marking the manifest — are handled by the scheduled reconciler and the location events below.

**Verification (2026-12-10).** (1) AWS documentation (S3 User Guide "conditional writes", PutObject API reference): `If-Match` and `If-None-Match` on `PutObject` for general purpose buckets, versioned or not (not S3 on Outposts); the first conditional write to finish wins, later ones get `412`; `409 ConditionalRequestConflict` for a conflicting concurrent operation (re-read the ETag and retry); `If-Match` on a missing object or a delete marker → `404`; SigV4 required; `If-Match` needs `s3:GetObject` as well as `s3:PutObject`; no extra charge. (2) AWSSDK.S3 4.1.4 (the version in use): `PutObjectRequest.IfMatch` / `IfNoneMatch`. (3) LocalStack 4.14 with the same SDK, unversioned and versioned buckets: 22/22 checks as documented (`412` for stale or existing, `404` after a delete or delete marker, quoted and unquoted ETags accepted, exactly one winner out of 25 parallel conditional writes); LocalStack never returned `409`, so that path is covered with a simulated failure. AWS behaviour itself is "pending AWS" (§12.7). (4) An exhaustive model of this protocol (two builders; state changes; lease expiries; crashes; `412`, `409` and unknown write outcomes): in every explored ordering the system converged to the latest authoritative state with `builtVersion = dirtyVersion`, and LOST never changed another builder's fields. Removing the conditional write (a plain PUT, equivalent to HEAD-then-PUT) or the generation check in the clear produced stale final states, so both are required; HEAD-then-PUT is therefore not an acceptable fallback.

#### Clearing "unpublished changes" (publish race, D5-2, approved 2026-12-09; D5-15 and D5-16, 2026-12-15)
The commit above writes only the Publishing table; **Publishing never writes the Menus table**. The Menus module handles `MenuPublicationCommitted` and `MenuPublishUnchanged` (D5-10) from the `events` queue with conditional updates on the menu header. Every draft edit and every catalog change event (F3 `CatalogChangeHandler`) does `ADD changeSeq 1` (source changes only), so any change after the snapshot started makes a clear fail and the flag stays `true`. A failed condition is the expected outcome, not an error.

| Event | Update on `T#{t}` / `MENU#{m}` | Condition |
|---|---|---|
| `MenuPublicationCommitted` PUBLISH, `MenuPublishUnchanged` | `SET hasUnpublishedChanges = false, publishedChangeSeq = :s, publicationRevision = :rev` (the only way to clear the flag) | `attribute_exists(PK) AND changeSeq = :s AND (attribute_not_exists(publicationRevision) OR publicationRevision <= :rev)`; for `:s = 0` the `changeSeq` part is `(attribute_not_exists(changeSeq) OR changeSeq = :s)` |
| `MenuPublicationCommitted` ROLLBACK / UNPUBLISH | `SET hasUnpublishedChanges = true, publicationRevision = :rev` | `attribute_exists(PK) AND (attribute_not_exists(publicationRevision) OR publicationRevision < :rev)` |
| Reactivation (`tenancy.tenant_status_changed`, status read fresh: active, previous `suspended` or `pending_deletion`; D6-12) | `SET hasUnpublishedChanges = true` on every menu of the business, then `REACTIVATION.handledStatusVersion = :v` | `attribute_exists(PK)`; skipped when the record already has `:v` or newer |

`:s` = `sourceChangeSeq`, `:rev` = the event's `pointerRevision` (D5-15). **D6-13:** a publish build notes the business's `status_version` before reading the draft and catalog; the fenced commit and the (now also fenced) UNCHANGED completion run only if it is unchanged, otherwise the build starts again — so a build that read the catalog before a suspension can't clear the flag the reactivation set. Duplicates are no-ops; a publication event older than one already applied is ignored; a missing header is never re-created. **Event payloads** (contracts in `Publishing.Contracts`; the tenant is the message attribute): `MenuPublicationCommitted { menuId, jobId, publicationType, publishNumber, pointerRevision, sourceChangeSeq (PUBLISH only) }`; `MenuPublishUnchanged { menuId, jobId, livePublishNumber, pointerRevision, sourceChangeSeq }`.

**`sourceChangeSeq` capture (D5-2, D5-16).** The build reads the draft through the Menus contract `IMenuPublishSourceApi.ReadForPublishAsync`, which takes `sourceChangeSeq` from the header before Publishing reads any catalog data. It is captured once per build attempt and overwritten on the job when a retried build re-reads; the commit or UNCHANGED transaction takes it from the same attempt's build result and writes it to `VER#n` (commit only) and to the outbox event.

**Why the read is consistent across query pages [D].** Read sequence: `META` (v1) → header → every page of the menu-partition query (its `META` item must equal v1) → `META` (v2), all strongly consistent; v1 ≠ v2 → retry, at most 3 attempts, then "unstable" (never a mixed result). DynamoDB guarantees: a transaction is all-or-nothing; a single `GetItem` is serializable with respect to transactions; a `Query` is read-committed, and with strongly consistent reads the rest of a query returns values committed while it runs ([AWS: transaction isolation](https://docs.aws.amazon.com/amazondynamodb/latest/developerguide/transaction-apis.html)). Every draft edit increments `META` in its transaction (PUB-4), and `META` only increases. An edit committed before v1 is seen by every later read; one committed after v2 by none; one committed between v1 and v2 (for example between two query pages) — or seen by any page — is committed before v2's serializable `GetItem`, so v2 > v1 and the attempt is rejected. Hence v1 = v2 proves that the header, every page and `META` show one draft state. Catalog events change only `changeSeq` (not `META`): the captured value may then be older than the current one, which makes the later clear fail — the intended safe side.

**Catalog changes the index doesn't show yet (D5-20, slice 5e).** The menus that use a changed item are found through GSI1 (doc 07 M6), which is eventually consistent. The consumer of the three catalog events therefore works in two steps:
1. *First lookup, at once.* Read all menu headers (consistent) and remember each `changeSeq`; mark the menus the index shows (`ADD changeSeq 1`, flag `true`); send `menus.catalog_coverage_check { itemIds, menus: { menuId: changeSeq }, renewals }` for the menus **not** marked, with a 60-second delay. Only then is the event acknowledged, so a crash anywhere in between repeats the step.
2. *Coverage check, after 60 seconds.* For each listed menu whose `changeSeq` is unchanged, read its placements with a consistent query on its own partition. If it places a changed item, the index missed it: mark it with the condition `changeSeq = :remembered`.

Why skipping a menu whose `changeSeq` moved is safe: the catalog change was committed before step 1 read the headers. A publish that captured the old value can't clear the flag any more, and one that captured a newer value reads the catalog after that change. The flag can be wrong only between the catalog change and the check, normally about a minute. Transient faults: SQS back-off, then a new message (15 minutes later, at most 96 times [A]); other errors and the end of that limit: DLQ.

**Open points for slice 5c (D5-16):** tenant profile, location time zone and image-processing completion can change the published menu without a draft edit or catalog event. 5c lists every snapshot input with its owner and change signal; each one is tracked (event → `changeSeq`) or resolved outside the snapshot; production-readiness gate before the pilot environment.

#### Public photo copies (D7-10, D7-11; decided 2026-12-23; built in slice 7a)
The media bucket is private, resized photos included; guests read **copies** in the public-data bucket.
- **Copy after the commit, before the manifest.** Once a PUBLISH or ROLLBACK is committed, the worker copies the resized photos named in that version's snapshot; only then may a manifest point to the version. [D] The manifest builder makes the copies, for the live menus it is about to list, so every rebuild also restores missing ones. A copy that fails stops the build: guests keep the previous manifest and the message is retried. A photo whose source was deleted meanwhile is logged and left out; it never hides the menu. A failed or superseded job copies nothing, so no unpublished photo becomes public.
- **Address.** `data/t/{tenantId}/photos/{assetId}/{size}.webp`, derived from the rendition key in the snapshot; the snapshot format doesn't change.
- **Removal.** A copy is removed only when no LIVE menu **and no retained version that can still be restored** references the photo (retention: D5-5, below; a version whose snapshot was purged no longer counts, and a photo deleted in Media can't be restored, D6-4). The check must be safe against a publish or restore running at the same time. The private original and the resized photos in the media bucket are never touched. [D] Only the reconciler removes copies, in this order: the photo is deleted in Media (new publishes and restores with it are refused); no job of the business is active; no live menu uses it on a second read. If a live snapshot can't be read, nothing is removed. The active-job check uses the WorkIndex, which can lag briefly in AWS: in the worst case a photo its owner has just deleted disappears from a menu published in the same moment. The cleanup of old versions (D8-10) removes the copies only its versions used, before their files; afterwards it reads the live menus again and restores a copy that a publish brought back in that moment.
- **Files.** `Cache-Control: public, max-age=86400` [D]: the content of an address never changes, but a removed copy should disappear from caches within a day.
- **Repair.** Copies are projections: the reconciler and `rebuild-public-files` restore missing ones from the media bucket and remove leftovers.
- **Suspension** keeps the copies (like snapshots, D5-14); **deletion** purges them with the tenant prefix.
- Protected tests: failure at each step, publish and restore against removal, a copy kept while a retained version references it, cross-tenant isolation, purge.

#### Other triggers that mark manifests dirty
- **Suspension, reactivation, deletion scheduling or cancellation:** the suspension takedown handler (above) marks all of the tenant's locations dirty. The builder outputs "unavailable" for blocked tenants, and those manifest paths are **invalidated** for fast takedown.
- **Location status or time-zone change (D6-14, slice 6c):** a database trigger writes `tenancy.location_changed` in the same transaction; Publishing marks that location dirty. An inactive location gets "unavailable"; the location **stays on its menus** (no draft change, D6-14 corrects the earlier text), so reactivating it shows the menus again without a republish.
- **Business market pack, default language or languages (D6-14):** `tenancy.tenant_profile_changed` (trigger) → every location of the business is marked.
- **Business or location name, tax setting or price note (D7-9, D7-14; slice 7a):** the same events and triggers, extended to these fields (migration `tenancy/0008`).
- **Lost events:** each build stores `builtInputs`, a hash of what it took from Tenancy (business status, version and name, market pack, languages, location status, name, time zone, tax setting and price note); the reconciler marks a location whose current inputs differ.
- **Tenant being deleted:** builders write nothing (doc 07 §7.3).

#### Failure handling

| Failure | Job state | Recovery | Editor sees | Guests see |
|---------|-----------|----------|-------------|------------|
| Second request while a job is active | (rejected) | Same request → existing job; different → 409 | "Publishing in progress" | — |
| Worker crash before claim | REQUESTED | SQS redelivers after the visibility timeout | "Publishing…" | Previous version |
| Worker crash during build | BUILDING, lease expires | Reclaimed; same draft → same hash | Delay | Previous version |
| Draft edited after the click | SUPERSEDED, lock released | Review and publish again | Message | Previous version |
| Validation error (also a price conflict, D7-8) | FAILED, lock released | Fix the draft, publish again (new job) | Error list | Previous version |
| S3 PUT fails | BUILDING | Retry with backoff; 5 attempts → FAILED + alarm | Delay or error | Previous version |
| Tenant blocked during publish | FAILED, lock released | — | "Account not active" | Unavailable or previous |
| Commit transient error | BUILDING | Retry | Delay | Previous version |
| Commit OK, manifest build fails | COMMITTED | `MANIFEST` stays dirty; SQS redelivers (DLQ after 5 failed receives; doc 06 §5.1); reconciler re-enqueues and alarms after 15 min | "Published, going live…" | **Previous manifest — consistent, never mixed** |
| Builder lease expired mid-write (stale write) | COMMITTED/LIVE | Failed clear re-marks dirty → rebuild | — | ≤ ~30 s stale |
| Retry after FAILED | New job | Lock was released, so publishing again simply works | — | — |

**Reconciler** (slice 6c, D6-15; every 5 min [A], one worker at a time through a PostgreSQL advisory lock; alarms = log entries and `menux.reconciler.*` metrics until the AWS phase; nothing written for a business being or already deleted). Found through the WorkIndex (`WORK#MANIFEST`, `WORK#JOB#{status}`, `WORK#ACTIVEJOB`) or the tenant registry, for **every** business, and repaired with the normal conditional operation in a scope of the item's tenant:
- the takedown check (step 5 above);
- `MANIFEST` dirty longer than 15 min without a valid lease → new `ManifestDirty` message (`requeuedAt`: one per period);
- COMMITTED jobs older than 5 min → the commit's marking if `awaitVersions` was never stored, a new marking for an awaited location that is neither dirty nor built, then the LIVE check;
- REQUESTED or BUILDING jobs older than 15 min without a valid lease → new job message (`requeuedAt`); the handler builds the job or ends it FAILED after its attempts, which releases the lock;
- an `ACTIVEJOB` older than 15 min whose job is missing or no longer REQUESTED/BUILDING → released (conditional on its `jobId`);
- a built manifest whose `builtInputs` differ from PostgreSQL → marked (D6-14);
- Menus' sweep: a reactivated business whose `REACTIVATION` record is missing or older → every menu marked (D6-12).
- the snapshot check (slice 6d, D6-16): every live menu's snapshot exists and the bucket keeps old versions, else an alarm (`menux.publishing.snapshots_missing`, `menux.publishing.snapshot_versioning_off`). It repairs nothing and never hides the menu: snapshots are stored content, not rebuildable files.
- photo copies (slice 7a, D7-10): missing copies of live menus' photos are made again; copies of deleted photos that no live menu uses are removed.
- QR and route files (slice 6e, D6-20): a `QR#`/`ROUTE#` item whose file is pending over 15 minutes gets a new projection message (doc 07 P12).
Everything it repairs is rebuildable from authoritative state, so reconciling is always safe; a failing sweep doesn't stop the others.

**Operator commands** (slice 6d; `dotnet MenuX.Host.Worker.dll <command> [--business <id>]`, run instead of the background services; no HTTP endpoint):
- `rebuild-public-files` (D6-17): marks every location that has a public file, of all businesses or one, so the normal builder rewrites it from the database. Idempotent; a location never published gets no file; suspended businesses stay taken down; businesses being or already deleted are skipped. Used after public files were lost or damaged (projection rebuild, doc 10 §12.2 group 5).
- `restore-snapshots` (D6-16): restores missing live snapshots from the newest earlier S3 version whose bytes match the recorded checksum, only while the snapshot is absent. If none matches, it names the menus to republish (exit code 1).

**Fault matrix** (slice 6d, D6-18): every step of publish, rollback, unpublish, public-file build, takedown and reactivation is failed once before it takes effect and, for writes, once after it took effect with the answer lost; each case must recover to the state of a clean run (`FaultMatrixTests`).

**Snapshot retention** (decided 2026-12-09, doc 13 §1h D5-5; **built in slice 8e-7; since D8-10 a Super Admin sets the age for all businesses, 12 months by default and never below 3**): retain the version referenced by `CURRENT`, the **latest 10** versions of each menu regardless of age, and every version published **within the last 12 months**; a version is eligible only when it is **both** outside the latest 10 **and** older than 12 months. Cleanup deletes only the snapshot object: the `VER#n` item stays, marked `snapshotPurged = true` with the purge date, and the publication audit history is kept; rollback to a purged version is not offered and old versions are never rebuilt. Safety: a snapshot object is deleted only when nothing references it (`CURRENT`, any retained `VER#`, an active publish or rollback; snapshots are content-addressed and may be shared); menus with an `ACTIVEJOB` are skipped; 7-day grace period; asynchronous SQS job, tenant-scoped and retry-safe; never for a tenant being deleted (ADR-09 purge); never affects the served menu. S3 lifecycle rules for noncurrent object versions (overwritten manifests, delete markers) are added in the AWS Terraform phase.

**Cache-control:**

| File | Cache-Control | Invalidated on |
|------|---------------|----------------|
| App assets (hashed) | `max-age=31536000, immutable` | — |
| `index.html` | `no-cache` (revalidate) | Deploy |
| `data/t/{t}/snapshots/{hash}.json` | `max-age=31536000, immutable` | — |
| `manifest.json` | `max-age=30` | Suspension, deletion |
| `data/t/{t}/photos/…` (D7-10, slice 7a) | `max-age=86400` | Removal, deletion (pending AWS) |
| `data/qr/{code}.json`, `data/routes/…` | `max-age=300` | Revoke, rename, deletion |
| 403/404 on `data/qr/*` | Error caching 60 s | — |

### 4.2 QR and route resolution (static)
1. `/q/{code}` → a **CloudFront Function** checks the code against `^[A-Za-z0-9_-]{22}$`. Malformed codes get `404` at the edge; valid ones are rewritten to the app shell `/index.html`.
2. The app fetches `/data/qr/{code}.json` (TTL 300 s; 403/404 cached 60 s). It contains `status`, `tenantId`, `locationId`, slugs and the manifest path (no menu: a code identifies a location, D6-20).
3. The app navigates client-side to `/m/{tenantSlug}/{locationSlug}`, fetches the manifest, then the snapshot.
- Shared links to `/m/...` read `/data/routes/{tenantSlug}/{locationSlug}.json` instead.
- QR and route files are projections of the authoritative `QR#`/`ROUTE#` items (doc 07 §3.3). A revoked code's file is overwritten with `{"status":"revoked"}` only and invalidated (the CloudFront invalidation is pending AWS; locally the file's 300 s cache applies). Built in slice 6e (backend; D6-20…D6-22); the guest pages are week 7 (ADR-05).
- Trade-off: three small sequential CDN fetches after the shell. If the performance budget fails, publish-time HTML rendering is the first option (§6.2).
- Code format and rate limiting: doc 07 §3.3.1, doc 09 §4.5–4.6.

### 4.3 Availability overlay — phase 2 (U6)
MVP-1 uses the `soldOut` flag on placements, applied on publish. In phase 2: a small `availability.json` per location (sold-out item IDs) with a ~10–15 s TTL, merged by the public app, giving near-real-time "86'd" updates without republishing.

### 4.4 AI job flow — phase 2 (ADR-08, ADR-15)
Design kept for phase 2. Admin uploads a photo/PDF (stored at `t/{tenantId}/ai-inputs/…`, 30-day lifecycle) → API checks the plan limit and quota → AI job item + outbox → `ai` SQS queue → worker calls Claude with **structured outputs** against a strict JSON schema (forced `tool_choice` isn't supported on the default model), effort set explicitly, `refusal` stop reasons handled → results stored as **suggestions** (`SUG#` items, doc 07 §3.4) → the editor accepts, edits or rejects → accepted content becomes a normal draft change. Allergens are extracted only when printed on the source and flagged "unverified". One concurrent AI job per tenant; size and page limits per job. Every call is metered per tenant (`ai_usage`). Model: `claude-opus-5-5` by default; a cheaper model only after measured evaluation.

## 5. Deployment and environments

### 5.1 Target production topology (phase 2, after the 12-week roadmap)

| Aspect | Recommendation [R] |
|--------|--------------------|
| AWS accounts | AWS Organizations: `management`, `security/log-archive`, `shared-services` (ECR, CI roles), `dev`, `staging`, `prod`. |
| Region | ADR-17 (draft): single environment in **`me-central-1`** (UAE) for the pilot environment and the UAE launch (weeks 9–12 use temporary `us-east-1` test deployments, doc 10 §12.6). Week 1: feasibility/service check only (no commitment); **region decision before the pilot environment**. If anything is missing, the blocker and fallback (`us-east-1`) go to the product owner before the decision changes. Terraform region-parameterized; `tenants.home_region`; CloudFront certificate and WAF in `us-east-1` (AWS requirement). US pilot users are told their data is stored in the UAE. Multi-AZ in production. |
| Network | VPC with public subnets (ALB, NAT) and private subnets (ECS, RDS). VPC endpoints for S3, DynamoDB, Secrets Manager, ECR to reduce NAT costs. |
| Compute | ECS Fargate (API: min 2 tasks across AZs; Worker: autoscale on queue depth). |
| CI/CD | GitHub Actions (assumed; confirm) using OIDC to assume AWS roles, no static keys. Build → test → container image to ECR → Terraform plan/apply → ECS rolling/blue-green deploy. |
| Terraform | Remote state in S3 with native S3 state locking (DynamoDB lock table is no longer needed on current Terraform versions); one state per environment per stack (`network`, `data`, `compute`, `edge`); shared modules. |
| DB migrations | EF Core migrations run as a one-off ECS task before deploy; expand/contract pattern. |
| Observability | OpenTelemetry SDK in .NET → CloudWatch / X-Ray (or a vendor). Dashboards per module; alarms on p95 latency, 5xx, DLQ depth, publish failures, AI spend. |

### 5.2 Development path (Rev 0.2, ADR-16)

| Stage | Weeks | Environment |
|-------|-------|-------------|
| Local | 1–8 | Docker: PostgreSQL, DynamoDB Local, LocalStack (S3, plus SQS from week 2), Keycloak (OIDC), Mailpit. Same SQS API and outbox relay as in AWS (ADR-18). Details: doc 10 §4, §12. |
| One AWS account | 9–12 | **Temporary test deployments in `us-east-1`** (2026-11-21; deploy, test, tear down; data discardable; not production-ready; doc 10 §12.6). The pilot/launch region stays per ADR-17 (Proposed). Same architecture as §3 with cost reductions: one environment, single-AZ RDS, Fargate in public subnets with tight security groups and no NAT Gateway, free gateway endpoints for S3/DynamoDB, budget alarms. **These are deliberate deviations from §5.1.** Not accepted for real pilot data until the §5.3 assessment is reviewed. |
| Production | Phase 2 | §5.1 topology. |

### 5.3 Learning environment with real pilot data — risk assessment (**DRAFT, NOT ACCEPTED**; draft 2026-11-21)

The single-account learning environment (§5.2) was designed for learning, not for real tenants. Before any **real pilot data** is stored in it, the product owner reviews this assessment. **The current setup is not accepted for pilot data until then.**

#### Risks

| # | Deviation from §5.1 | Risk with real pilot data | Likelihood / impact |
|---|---------------------|---------------------------|:-:|
| E1 | One AWS account for experiments **and** pilot data | A learning experiment, an IAM mistake or a `terraform destroy` reaches pilot data | Medium / **High** |
| E2 | Fargate tasks in public subnets (no NAT Gateway) | A security-group mistake exposes a task directly to the internet | Low / High |
| E3 | Single-AZ RDS | An AZ or instance failure takes the admin portal down until restore (guest menus keep working: they're static on CloudFront) | Low / Medium |
| E4 | Compute stack designed to be destroyable or scaled to zero | The admin portal is unavailable outside working hours, or removed by mistake | Medium / Medium |
| E5 | PITR set to 7 days for learning (doc 08 §6) | Too short to notice and recover from silent data damage | Medium / Medium |
| E6 | No separate staging: deploys go straight to the pilot environment | A broken deploy or migration hits pilot venues | Medium / Medium |
| E7 | Tenant isolation enforced in the application only (until T1) | One code bug could expose another tenant's DynamoDB data | Low / **High** |
| E8 | Detection services not defined for the learning environment | An intrusion or misuse goes unnoticed | Low / High |
| E9 | No external pen test before the pilot | Unknown vulnerabilities (no payments or guest personal data reduce the impact) | Low / Medium |

#### Minimum safeguards before real pilot data (proposed gate checklist)

| Gate | Safeguard | Addresses | Effort (rough) |
|------|-----------|-----------|----------------|
| G1 | **T1: DynamoDB tenant-scoped access policies** (`LeadingKeys` session policies) in place and covered by tests | E7 | 2–3 days |
| G2 | **Separate the pilot from experiments.** Recommended: a second AWS account (Organizations) for the pilot environment. Minimum: a separate Terraform state, with experiments never run against it | E1 | ½–1 day |
| G3 | **Protect the data stack:** deletion protection on DynamoDB and RDS; `prevent_destroy` on data resources; PITR **35 days**; RDS backups ≥ 14 days; S3 versioning; a restore drill completed | E1, E5 | ½ day + drill |
| G4 | **Network hardening:** task security groups accept traffic only from the ALB; RDS in private subnets with no public access; ECS Exec disabled (or audited); no SSH | E2 | ½ day |
| G5 | **Availability:** scale-to-zero disabled during the pilot; at least 1 API task (2 recommended); single-AZ RDS **accepted only with disclosure** in the pilot terms | E3, E4 | Config |
| G6 | **Access:** root MFA, IAM Identity Center, no long-lived keys, least-privilege task roles, CI deploys through OIDC | E1, E8 | Already planned |
| G7 | **Detection:** CloudTrail, GuardDuty, budget alarms, alarms for 5xx, SQS DLQ depth and stuck jobs, and purge failures; 30-day log retention | E8 | ½ day |
| G8 | **Deploy safety:** protected tests required in CI; rollback to the previous task definition documented and tried once; expand/contract migrations only | E6 | ½ day |
| G9 | **Encryption and secrets:** KMS at rest everywhere, TLS everywhere, secrets only in Secrets Manager | — | Already planned |
| G10 | **Focused security review** completed, with no open critical or high findings | E9 | 1 day |
| G11 | **Runbooks:** publish stuck, purge failed, restore from backup, incident contact | E3, E6 | ½ day |
| G12 | **Pilot legal (L-US):** pilot terms including UAE storage and single-AZ disclosure, privacy notice, incident contact | — | Outside engineering |

**Residual risks that would be accepted for the pilot (only if you approve):** single-AZ database (E3), no external pen test before the pilot (E9; required before the UAE launch), no multi-region disaster recovery.

**Cost notes:** a second AWS account is free; GuardDuty and CloudTrail cost little at this volume; Multi-AZ RDS roughly doubles database cost, which is why it's proposed for production only; private subnets with a NAT Gateway or interface endpoints add a fixed monthly cost (check current pricing).## 6. Key trade-offs

### 6.1 Modular monolith vs. microservices
**Choose the modular monolith.** Microservices would add distributed transactions, service discovery and N deploy pipelines to a product that has neither the team size nor proven scale to justify them. The modules are designed so that the most likely candidates to split out later (Public read, Ordering, AI worker) can be extracted.

### 6.2 Public application hosting (ADR-05, accepted 2026-12-22)

**Rendering modes compared:**

| Mode | What happens | Fit for MenuX |
|------|-------------|---------------------|
| **Static prerendering (SSG)** | HTML generated **at build time** for routes known at build time | Only for the **app shell** and fixed pages (not found, unavailable, about). Tenant menus are runtime data that changes on every publish, so they can't be prerendered at build time without rebuilding and redeploying the app per publish. |
| **Dynamic SSR** | A Node.js server renders HTML **for every request** (cacheable at the CDN) | Faster first paint and SEO, but it adds a Node runtime beside .NET, puts compute in the public path (contradicting ADR-04), and adds cost and operations work. |
| **Client-side rendering (CSR)** | The browser renders from JSON | Works with static hosting; content appears after the JS and JSON load. |
| **Publish-time rendering** (future option) | The worker renders HTML per menu at publish time and writes it to S3 | Static hosting, fast first paint and SEO, but needs a rendering pipeline and regeneration of all pages on every app release. |

**Decision (MVP-1; accepted by the product owner 2026-12-22, option A, doc 13 §1j):** an Angular **static build** (static output mode, no server bundle), producing a **prerendered app shell** plus **CSR** of the CDN JSON (manifest, snapshot). **No SSR server.**
- Hosting: S3 bucket for the app plus CloudFront. A **CloudFront Function** rewrites `/q/*` and `/m/*` to `/index.html`. Hashed assets are cached as immutable; `index.html` has a short TTL with revalidation.
- **Don't** use distribution-wide 403/404 → `index.html` custom error responses. They would turn missing data files into HTML `200` responses and hide real errors.
- **A missing data file must answer `404`, not `403`** (slice 7c) [D]: the guest app says "unknown QR code" only for `404`. S3 answers `403` for a missing object when the caller may not list the bucket, so CloudFront's access to the public-data bucket needs `s3:ListBucket` too. A listing itself must not be reachable: only the known paths are served. Pending AWS.
- Shell requirements: inline critical CSS, skeleton UI, zoneless change detection, no heavy UI component library, strict bundle budgets enforced in CI, all text from JSON (no tenant data in the shell).
- The admin portal is also a static CSR SPA (it needs no SEO), on its own hostname (X-5).
- **Separate build (D7-2):** `projects/public` is its own Angular build. It imports no admin application code, admin UI library or unnecessary dependency; an automated check fails the build otherwise.
- **Data path (D7-3):** the guest app fetches only published static files (QR, route, manifest, snapshot, images) from the public hostname. It has no client for the admin API, and no guest request reaches PostgreSQL or DynamoDB (ADR-04).
- **One build for `en` and `ar` (D7-5):** the language is chosen at run time, right-to-left included; no build or deployment per language.
- **Rev 0.3 amendments (ADR-05):** guest UI labels come from **runtime JSON dictionaries** loaded with the shell (Angular's compile-time i18n would need one build per locale); a supported-browser matrix that includes **in-app browsers** opened from camera and messaging apps; an architecture lint rule forbidding imports from admin libraries or large UI kits in the public project.
- **Arabic and right-to-left (ADR-19, accepted 2026-12-02):** both apps support right-to-left from day one (CSS logical properties, `dir` per language, mirrored icons), with `en` + `ar` dictionaries and an Arabic web font inside the bundle budget; RTL and Arabic rendering are tested in CI.
- Verify the exact Angular configuration names (output mode, per-route render modes) for the Angular version chosen at environment preparation (doc 10 §3).
- **Revisit trigger (2026-12-22):** the performance target fails (§6.2.1), or restaurant-specific search results or rich WhatsApp/social link previews become launch requirements → evaluate **publish-time rendering** (option C; it keeps static hosting). Dynamic SSR (option B) stays out of scope unless there is a compelling architectural reason.

#### 6.2.1 Guest app performance budget (D7-4)

| Budget | Target | Definition |
|--------|--------|------------|
| Transfer size (NFR-PERF-02) | < 150 KB | **Compressed** bytes sent over the network (gzip or Brotli, as delivered), 1 KB = 1,000 bytes [D]. First visit with an empty cache, from opening the QR address until the menu is shown. Counts everything except images [D]: HTML, CSS, JavaScript, the UI dictionary, web fonts (ADR-19: the Arabic font is inside the budget) and the QR, manifest and snapshot files. |
| First contentful paint (NFR-PERF-01) | < 1.5 s at the 75th percentile | Mid-range phone on 4G. |

- **Uncompressed size is not the budget.** Angular's build budgets check raw sizes, so they are only an early warning; the CI check measures compressed bytes.
- [D] The menu itself counts, and a snapshot may be up to 500 KB uncompressed (doc 06 §6.1), so the check runs against a fixed **reference menu** in English and in Arabic. It is the 60-item sample menu in `infrastructure/local/demo-data/menu.mjs` (D7-13), about 10 KB compressed.
- **Automatic check (slice 7e, in CI):** `e2e/guest.spec.mjs` adds up what the browser receives, response headers included, and fails at 150 KB. First result (2026-12-24, local): **121 KB in English, 144 KB in Arabic**, photos excluded: scripts 53 KB, fonts 48 KB (Arabic adds 23 KB), menu 11 KB, the rest 9 KB. Without headers that is 115 and 138 KB. The Arabic page has 6 KB left, so a much larger menu would pass the limit.
- **With a menu design (2026-12-27, doc 13 §1l):** the design's stylesheet, drawings and fonts are files of their own, loaded only for a menu that uses the design, and they replace the standard fonts instead of adding to them. Measured the same way (local, Chrome): **Classic Heritage 120.7 KB in English and 145.4 KB in Arabic**; **Garden Fresh 126.1 and 134.0 KB** (no second font in Arabic); **Modern Minimal 109.2 and 132.9 KB**; **Rustic Vintage 144.7 and 147.6 KB**; **Contemporary Arabic 132.2 and 134.7 KB**; **Dark Elegance 141.6 and 144.9 KB**; **Modern Bistro 124.9 and 132.8 KB**; **Rustic Bistro 142.9 and 135.0 KB**; the standard look 121.5 and 145.2 KB. Rustic Vintage in Arabic keeps the least room (2.4 KB), so every further design needs this measurement before anything else.
- **With a font combination (2026-12-27, doc 13 §1l), English and Arabic:** Café Sign 129.7 and 143.1 KB; Fresh Market 121.4 and 118.9; Trattoria 149.0 and 132.4; Elegant Heritage 149.0 and 132.6; Gallery 130.2 and 143.9; Printing Press 137.1 and 147.3; Calligrapher 132.2 and 145.2; Luxury Editorial 131.1 and 145.4. Elegant Heritage and Trattoria in English keep the least room (1.0 KB): code added to the guest app has to fit into it, or these two need a smaller file first.
- **Design files, pending AWS:** `design-{template}-{version}.css` and `type-{key}-{version}.css` have no content hash in their names, so the public host must serve them with a short cache time or revalidation, like `index.html`; the fonts and drawings they use are hashed. The admin host must allow its own frame for `/preview/` (`frame-ancestors 'self'`); the public host keeps `frame-ancestors 'none'`.
- **Speed check (slice 7e, in CI):** `scripts/check-guest-speed.mjs`, Lighthouse 13.9.1, its default mobile profile (simulated: 150 ms round trip, 1,638 kbit/s, processor 4 times slower), 5 visits per language, 75th percentile. First result (2026-12-24, local): **first paint 0.75 s** in both languages (limit 1.5 s). The largest part of the page, normally the header photo, takes 2.6 s; no limit is set. The first paint is the loading page, not the menu.
- **Speed with a design (2026-12-28, local, once; not in CI):** six pages with the heaviest font combinations: first paint 0.75 s, as without a design (`check-guest-speed.mjs` with the names of example pages). Time until the **menu** is visible, on a throttled connection (150 ms, 1.6 Mbit/s, processor 4 times slower), 4 visits, 75th percentile: 1.8 to 2.1 s with and without a design, also with about 200 dishes; its own fonts follow after 2.1 to 3.2 s, and the text is readable before that. No target is set for either.
- **Measuring, in two steps.** (1) Week 7, on every change: Lighthouse in CI with a throttled 4G mobile profile (the exact profile is recorded with the tool version), 75th percentile over repeated runs. (2) A real mid-range phone on a real 4G connection. This needs a public address, so it is **pending AWS** (weeks 9–12, doc 10 §12.7) and must pass before the pilot. The iPhone and Android tests are also done before the pilot, not in week 7 (D7-15); on the local network they check behaviour, not 4G speed.
- [R] Also report the time until the **menu** is visible: the first paint can be only the loading skeleton. No target is set for it yet.

#### 6.2.2 Supported browsers of the guest app (D7-6)

[R] Proposed matrix. How each app opens a link differs by app version and phone settings, so the last column decides, not the assumption. Minimum versions are fixed at the start of week 7 from the supported-browser list of the Angular version in use, and recorded in `versions.md` and the project's browser list.

| Group | How guests get there | Support | Tested by |
|-------|----------------------|---------|-----------|
| Safari on iPhone | Camera app | Full | WebKit in CI + real phone |
| Chrome on Android | Camera app, Google Lens | Full | Chromium in CI + real phone |
| Samsung Internet | Camera app on Samsung phones | Full | Real phone |
| In-app browser of a camera or scanner app (iPhone, Android) | The app opens the link itself | Full | Real phones |
| In-app browser of WhatsApp, Instagram and Facebook (iPhone, Android) | Link in a chat, profile or post | Full | Real phones |
| Current Chrome, Edge, Firefox and Safari on a computer | Shared link | Works; not optimized | Chromium and WebKit in CI, short manual check |
| Older browsers, or JavaScript switched off | Any | A readable message instead of an empty page | CI |

- **"Full" means, in English and Arabic:** the QR link opens the menu; layout direction, language switch and Arabic font are right; schedules use the location's time zone; the "unavailable" and "no longer valid" pages show; photos load; it works when the app blocks storage or cookies.
- **Record for every real-phone check:** phone, system version, app and version, date, result. In-app browsers can't be reproduced reliably in CI, so this list is repeated before the pilot and before the UAE launch [R].
- Status 2026-12-24: the guest page exists (slice 7c), checked in desktop Chrome at 390 and 320 px wide, in English and Arabic; no phone tested yet. Slice 7e adds the CI browser checks: Playwright with Chromium, WebKit and Firefox, phone and computer sizes; every row marked "CI" and every item of "Full" above except the real phones.

### 6.3 ECS Fargate vs. Lambda for the API
- Fargate: steady cost (~2 tasks always running), no cold starts, simple long-lived connections (SSE/WebSockets for order board), standard ASP.NET hosting.
- Lambda: scales to zero, but cold starts for .NET, connection management to PostgreSQL (needs RDS Proxy), and awkward for real-time order streams.
- **Choose Fargate for API and worker.** Lambda is fine for small event handlers (e.g., S3 image-processing trigger) if preferred.

### 6.4 RDS PostgreSQL vs. Aurora Serverless v2
- MVP-1 has no orders, so PostgreSQL load is tiny → **RDS PostgreSQL on a small Graviton instance**: single-AZ in the learning environment, Multi-AZ in production.
- If ordering is in scope with spiky load → Aurora Serverless v2 is worth evaluating.

### 6.5 Cognito vs. self-hosted identity (e.g., ASP.NET Identity / Duende / Keycloak)
- Cognito: managed, cheap at low volume, MFA built in. Customizing its UX is limited and migrating away from it later is hard.
- **Recommend Cognito** for v1, unless enterprise SSO (SAML/OIDC per tenant) is a near-term requirement. In that case evaluate alternatives early (doc 11, U9). Locally, Keycloak stands in as the OIDC provider (ADR-06).
- **Proposed (Rev 0.3 draft, pending approval): BFF cookie session.** ASP.NET Core performs the OIDC code flow server-side and issues an HttpOnly, Secure, SameSite=Strict cookie on the admin hostname; the SPA never holds tokens. The app reads only `iss` + `sub`; identities are stored provider-neutrally (`idp_issuer`, `idp_subject`).

### 6.6 Real-time for orders (future; out of MVP-1)
Server-Sent Events from ASP.NET for the staff board (simple, works through ALB), with a Redis-free fan-out at first: one API instance per connection, polling PostgreSQL `LISTEN/NOTIFY` or a short-interval query. Revisit with ElastiCache or API Gateway WebSockets if connections grow beyond a few thousand.
