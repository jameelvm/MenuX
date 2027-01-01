# 13 — Decision Confirmation (pre-baseline)

Revision 0.3 (draft) · Date: 2026-11-21 · Basis: [doc 12](12-architecture-signoff.md)

> **Status: provisional — awaiting explicit confirmation.** Correction 2026-11-21: an earlier session note recorded P1–P21, the US launch market and doc 10 §12 as approved. The product owner has stated these approvals were not explicitly given, so they are **unconfirmed**. Apart from the week-1 start decisions in §1b (W1–W3), nothing in this document is approved, and ADR statuses in doc 11 are Proposed for these items.
>
> The §4 changes have been drafted into docs 01–11 as proposals (Rev 0.3 draft); they take effect only after confirmation.
>
> **Week 1:** week-1 foundation work is approved (W1–W3, §1b). **Week-2 gate decided 2026-11-21 (§1d):** C5, ADR-06, ADR-18 (SQS), U4, U7. **Week-3 gate decided 2026-12-02 (§1e):** ADR-09 (P5), C4 + ADR-19 (F6, F7), P12/U3, P14/U5, U10; ADR-17 stays Proposed. **Week-3 closing decisions 2026-12-06 (§1f):** F3 (catalog change events), T10 (presigned POST in the AWS phase), upload policy, market-pack values stay assumptions. **Week-4 gate decided 2026-12-06 (§1g):** P15/U6, P2 (admin app), T9, F4, wider week-4 UI scope, schedule rules; ADR-05 stays Proposed. **Week-5 gate decided 2026-12-09 (§1h):** ADR-10 accepted with the `changeSeq` publish-race mechanism, P17/U11, ADR-04 accepted, version retention (b) with cleanup deferred. **Week 7, decided 2026-12-22 (§1j):** ADR-05 accepted (guest app, option A). **Week-7 plan approved 2026-12-23 (§1j):** D7-7…D7-15. C1 stays open for the other P-items; later work waits only for the specific decisions it needs (§1c).

---

## 1. Provisionally agreed (product owner, 2026-11-21)

| # | Decision | Reference | Note |
|---|----------|-----------|------|
| P1 | **Approved 2026-12-09 (§1h, D5-4).** ADR-04 static public projections, **with doc 12 changes** | doc 12 §2 | Separate hostnames (X-5), cache-control table |
| P2 | **Approved: admin app 2026-12-06 (§1g, D4-2), guest app 2026-12-22 (§1j, D7-1…D7-6).** ADR-05 static Angular shell + CSR, **with changes** | doc 12 §2 | Runtime UI dictionaries (`en` + `ar`), in-app browser matrix; **Arabic/RTL from day one** (draft 2026-11-21) |
| P3 | **Approved 2026-11-21.** ADR-06 Fargate + Cognito (Keycloak locally), **with changes** | doc 12 §2 | Provider-neutral identity columns (X-2), token contract tests |
| P4 | ADR-08 AI suggestions need human approval, **with changes** | doc 12 §2 | No allergen inference; AI inputs under the tenant prefix |
| P5 | **Approved 2026-12-02 (§1e, D3-1).** ADR-09 TenantIndex deletion, **with TI-1…TI-13** and F5 | doc 12 §3 | TI-5 restated for ADR-18 (no Streams) |
| P6 | **Approved 2026-12-09 (§1h, D5-1, D5-2).** ADR-10 authoritative pointer, **with PUB-1…PUB-8** | doc 12 §4 | |
| P7 | ADR-11 QR IDs + rate limiting, **with changes** | doc 12 §2 | Edge format check; WAF in `us-east-1` |
| P8 | ~~Poller-only job dispatch (PUB-9)~~ **Superseded 2026-11-21 by ADR-18 (Amazon SQS via outbox relay).** | doc 12 §4.3 | Streams → Pipes dropped from MVP-1 |
| P9 | **Approved 2026-12-09 (§1h, D5-4).** TTL-based manifest refresh, ~30 s (PUB-12) | doc 12 §4.4 | Invalidate only on revoke, rename and suspension |
| P10 | QR automatic IP blocking → phase 2; alarms in MVP-1 | doc 12 §2 ADR-11 | |
| P11 | **Approved 2026-11-21.** BFF cookie session for the admin portal (T2) | doc 12 §2 ADR-06 | |
| P12 | **Approved 2026-12-02 (§1e, D3-3).** U3: reuse items across menus; per-menu price override; no location pricing | doc 12 §6 | Location pricing phase 2 |
| P13 | **Approved 2026-11-21.** U4: hotel outlets = locations; no hierarchy above the tenant | doc 12 §6 | |
| P14 | **Approved 2026-12-02 (§1e, D3-4).** U5: multilingual model; up to 4 extra languages, entered manually; no AI translation | doc 12 §6 | **Arabic + English end to end in MVP-1**, including right-to-left; full multi-language admin UI required before the UAE launch |
| P15 | **Approved 2026-12-06 (§1g, D4-1).** U6: schedules in MVP-1; real-time sold-out in phase 2 (sold-out flag via publish) | doc 12 §6 | **Plus date-range overrides** (Ramadan, holidays) (draft 2026-11-21) |
| P16 | **Approved 2026-11-21.** U7: SaaS billing deferred; static plan limits + `tenants.plan_key` | doc 12 §6 | |
| P17 | **Approved 2026-12-09 (§1h, D5-3).** U11: no publish approval workflow | doc 12 §6 | |
| P18 | Ordering, online payments, SaaS billing outside MVP-1 | ADR-12, doc 12 §8 | Already accepted for ordering/payments; billing confirmed as deferred |
| P19 | AI menu import as the first AI capability, **behind human review** (ADR-15) | ADR-08, ADR-15 | Supported. **Timing: phase 2** (2026-11-21), together with the Claude API integration. |
| P20 | U12: **about 20 h/week**. Learning priorities: (1) DynamoDB + consistency, (2) AWS + Terraform, (3) Angular, (4) security fundamentals, (5) testing, CI/CD, observability, production readiness | doc 10 §12 | Provided 2026-11-21 |
| P21 | 12 weeks = local MVP-1 + first AWS environment; **critical consistency, isolation and recovery tests are never cut** to fit the schedule | doc 10 §12.2 | Provided 2026-11-21 |

### 1a. Market-strategy items adopted as drafts (draft 2026-11-21, Option B chosen)

| # | Draft item | Where |
|---|-----------|-------|
| D1 | C4: pilot/validation market **United States**; target commercial launch market **UAE** | C4 below |
| D2 | ADR-17 rewritten: `me-central-1` proposed from week 9; **week-1 feasibility/service check only**, region decision before week 9; blocker and fallback presented before any change; storage in the UAE disclosed to US pilot users | doc 11 ADR-17 *(Later update 2026-11-22, recorded 2026-12-02: the region decision was moved from "before week 9" to "before the pilot environment"; see ADR-17 and doc 10 §12.7. The draft text above is kept as originally recorded.)* |
| D3 | ADR-19 (new): market-neutral core with market packs; nothing market-specific hard-coded | doc 11 ADR-19 |
| D4 | P2, P14, P15 updated; F6 (Unicode/Arabic normalization) and F7 (market packs) revised; about 3–5 days of work **without squeezing the protected tests or the 12-week frame** | doc 14 §3, doc 10 §12 |
| D5 | Optional `containsPork`, `containsAlcohol`, `halalStatus` fields; rules pending UAE research | doc 02 FR-CAT-09, doc 07 |
| D6 | C1 remains **unconfirmed** except P3, P11, P13, P16 (approved) and P8 (superseded); C5 answered 2026-11-21 | §1d, §2 |
| D7 | Doc-by-doc changes and split legal tracks, all as Rev 0.3 draft; **not committed or pushed** | docs 01–14, README |

**Update 2026-12-02 (§1e):** D1 (C4), D3 (ADR-19) and the F6/F7 parts of D4 are **decided**. ADR-17 (D2) remains **Proposed**: region decision before the pilot environment. P2 and P15 (rest of D4) stay open until their week. D5's fields are part of the UAE pack skeleton; their rules stay pending UAE research (L3).

### 1b. Confirmed week-1 start decisions (product owner, 2026-11-21)

| # | Decision | Answer | Limits |
|---|----------|--------|--------|
| W1 | Allow week-1 foundation work while C1 and C5 remain open | **Yes** | Later work stays gated by the specific decisions in §1c |
| W2 | Approve the week-1 scope (doc 10 §12.1 week 1; doc 14 §6) | **Approved** | Week 1 only. **Doesn't** approve the full architecture or roadmap. **No running AWS application resources and no real tenant data** in this phase |
| W3 | Local orchestration | **Plain Docker Compose** | — |

### 1d. Confirmed week-2 gate decisions (product owner, 2026-11-21)

| # | Decision | Answer | Notes |
|---|----------|--------|-------|
| C5 | Roadmap doc 10 §12, weeks 2–12 | **Approved as written** | Planned work isn't moved, deferred or removed because of time. If behind, the end date slips and the order is kept; §12.3 is a priority order, not a cut list. Protected tests unchanged |
| ADR-06 | Hosting and identity (P3, P11) | **Accepted** | ECS Fargate for API and Worker; Cognito in AWS; Keycloak locally; Admin BFF cookie session; provider-neutral `idp_issuer` + `idp_subject` |
| ADR-18 | Background jobs | **Accepted (rewritten)** | **Amazon SQS from MVP-1**; no database polling as the job queue; transactional outbox relay for reliable enqueue; DLQs; idempotent handlers; SNS later when fan-out is needed. **Supersedes P8 and F1**; F2 (no FIFO) and F3 (no Streams) kept. Local: same LocalStack 4.14.0 image with `sqs` |
| U4 / P13 | Outlets; hierarchy | **Approved** | Each hotel outlet is a location under its tenant; no hierarchy above the tenant in MVP-1 |
| U7 / P16 | SaaS billing | **Approved** | Stripe subscription billing deferred beyond MVP-1; `tenants.plan_key` + static plan limits; `plan_key` stays linkable to the deferred `billing` schema |

| ADR-18 settings | DLQ policy | **Confirmed** | 5 failed receives → DLQ; 14-day DLQ retention; queues `publishing`, `media`, `tenancy`, `events`; DLQ alerting/inspection/redrive documented (doc 06 §5.1) |
| SQS schedule | Build order | **Confirmed** | Week 2: minimal LocalStack SQS + outbox relay + consumer (with the deletion skeleton); week 3: media processing; week 5: publishing-specific work |
| Test deployments | Region and lifecycle | **Confirmed** | `us-east-1`, temporary (deploy, test, tear down; data discardable; not production-ready); only state storage and the budget alert persist; teardown limited to MenuX test resources (doc 10 §12.6). ADR-17 unchanged (Proposed) |
| Budget | AWS budget alert | **Confirmed** | USD 25/month alert, not a cap; recipient = product owner's email, kept out of the repository |
| State bucket | Terraform state | **Confirmed** | `us-east-1`; encryption, versioning, public access blocked |
| L6 | Libraries | **Confirmed** | SkiaSharp (images), QRCoder (QR codes) |
| Signup | Tenant creation (doc 03 J1 open item) | **Confirmed 2026-11-23** | **Self-service:** anyone can create an account; after verifying their email they can create a tenant and become its Owner |
| Email verification | Where it is enforced | **Confirmed 2026-11-23** | **Both** the identity provider (login completes only for verified emails; Keycloak `verifyEmail`, Cognito confirmation) **and** the API (no MenuX user without `email_verified`; tenant creation re-checks; DB constraint) |
| First-login profile | Source of profile data | **Confirmed 2026-11-23** | Email, email-verified and name read from the ID token **once**, at first login, to create the MenuX user; afterwards the MenuX database is the source of truth for profile, memberships and permissions; the session keeps only `iss` + `sub` (ADR-06 unchanged) |
| Billing readiness | Subscription or trial required for restaurant use | **Confirmed 2026-11-23, rules pending** | Architecture ready (commercial-state fields next to `plan_key`, one access-policy seam); **no trial duration, pricing or access rules assumed** — finalised in the billing phase. U7 unchanged (billing deferred) |
| AWS timing | When AWS work happens | **Confirmed 2026-11-22** | No AWS deployment until the final AWS phase (weeks 9–12): no state bucket, budget, OIDC provider, deployer role or test environment before then; no SSO profile or account ID needed yet; Terraform prepared locally (`fmt`/`validate` only); AWS-only checks pending (doc 10 §12.7) |

C1 is therefore decided for **P3, P11, P13, P16** (approved) and **P8** (superseded); since 2026-12-02 also **P5, P12, P14** (§1e). The other P-items stay open until their week in §1c.

### 1e. Confirmed week-3 gate decisions (product owner, 2026-12-02)

Restated by Claude and confirmed by the product owner **exactly as written** below. Not changed by these decisions: C1 for the remaining P-items, ADR-17 (Proposed), legal items L1–L7.

**D3-1 — ADR-09 → Accepted (P5 approved, with TI-1…TI-13 and F5)**
- Every tenant-owned item in every DynamoDB module table carries `TENANT_PK`/`TENANT_SK`, indexed by a keys-only `TenantIndex` on that table.
- `DynamoItemWriter` (BuildingBlocks) is the only DynamoDB write path, including transaction and batch members. It always sets `TENANT_PK`/`TENANT_SK`; requires `attribute_exists` unless an intentional upsert is explicitly allowed (F5: `MANIFEST`, `TENANTGUARD`, counters); allows only `[A-Za-z0-9_-]` in key segments and no user text in table keys; never removes `PK`, `SK` or `TENANT_*`. PartiQL is not used.
- Mandatory tests stay: an architecture test forbidding SDK write calls outside BuildingBlocks, and the coverage scan (TI-3): every local table is scanned and any item without tenant keys that isn't on the platform-item allow-list fails.
- Media has its own table with a TenantIndex (TI-4). Deletion follows doc 07 §7.3 (full orchestration in week 8).
- **TI-5, restated for ADR-18:** no DynamoDB Streams in MVP-1. Purge deletes write no outbox records, so they trigger nothing downstream, and every SQS handler drops messages for tenants that aren't `active`. If Streams are introduced later, their consumers must ignore `REMOVE` records for non-active tenants and for TTL deletions.

**D3-2 — C4 answered; ADR-19 → Accepted; F6 and F7 approved; ADR-17 stays Proposed**
- C4: pilot/validation market **United States**; target commercial launch market **United Arab Emirates**.
- ADR-19: everything market-specific lives in market packs; nothing market-specific is hard-coded. US pilot pack: USD; `en-US`; FDA nine major allergens; prices shown before tax. UAE pack (skeleton in MVP-1): AED; `ar-AE` + `en`, right-to-left; `containsPork`, `containsAlcohol`, `halalStatus` attributes. The UAE allergen scheme (GSO/Codex), VAT-inclusive display and attribute rules stay **to verify** (legal item L3). Allergens are stored as canonical codes and shown through each pack's scheme.
- F6: names in GSI1 sort keys are normalized Unicode/Arabic-aware (NFKC, case folding, diacritics and tatweel removed, alef/ya/ta-marbuta variants unified) and truncated to 100 code points. F7: market packs replace the earlier US-only defaults.
- ADR-17 stays **Proposed**: the AWS region decision is due before the pilot environment; this decision doesn't change the region.

**D3-3 — P12 / U3 → Approved**
- Catalog items can be reused across multiple menus. Each menu can override an item's price on the item's placement (`priceOverride`).
- Location-specific pricing is excluded from MVP-1 and deferred to phase 2 (workaround: a separate menu per location).

**D3-4 — P14 / U5 → Approved**
- Names and descriptions are stored as multilingual maps (`{language: text}`) from day one.
- MVP-1 supports the tenant's default language plus up to four additional languages, entered manually.
- Arabic and English work end to end, including right-to-left.
- No AI translation in MVP-1 (phase 2 writes suggestions into the same maps). The full multi-language admin UI is required before the UAE commercial launch.

**D3-5 — U10 → Approved**
- Food shops are in MVP-1 only when they sell products through a menu (e.g., bakeries, delis, takeaway counters).
- Price per weight and prepacked-food labelling are excluded from MVP-1.
- Prices are stored as an extensible object containing `amount` and `currency`, so a unit can be added later without a migration.

*Note (cross-reference, not part of the decisions):* FR-CAT-07 already stores prices in minor units, so `amount` is in minor units.

*Follow-up approval (product owner, 2026-12-02, after the review of the recorded decisions):* the per-menu `priceOverride` on placements and the modifier `priceDelta` use the same `{ amount, currency }` price object (doc 07 §2).

### 1h. Week-5 gate decisions (product owner, 2026-12-09)

Proposed by Claude in writing on 2026-12-08 (publish race, version retention, week-5 gate) and decided by the product owner in writing on 2026-12-09. Not changed: C1 for the remaining P-items, ADR-05 (Proposed), ADR-11 (Proposed, week 6), ADR-17 (Proposed), F2, legal items L1–L7.

**D5-1 — ADR-10 (P6, PUB-1…14, F4) → Accepted**, including the publish-race mechanism in D5-2. Full design: doc 04 §4.1, doc 07 §3.3.

**D5-2 — Publish-race protection (F3 week-5 requirement) → Approved: `changeSeq`**
- The menu header (Menus table) carries `changeSeq`, a counter that only increases. It is incremented by **every draft edit** (inside the existing M3 transaction, with `hasUnpublishedChanges = true`) and by the **F3 `CatalogChangeHandler`** when it processes a catalog event (`ADD changeSeq 1 SET hasUnpublishedChanges = true`, still `attribute_exists`). This amends the F3 implementation note of 2026-12-06 (D3-6): the handler still never changes `META` or `draftVersion`, so a catalog change never causes an editor `409`.
- The publish job reads the header consistently and captures `sourceChangeSeq` **before reading any catalog data** (order: `META` v1 → header and menu partition, where `sourceChangeSeq` is taken → `META` v2 → catalog items). It is stored on the job and `VER#n` and carried in `MenuPublicationCommitted`.
- **Module ownership is preserved:** the Publishing commit writes only the Publishing table. Publishing never writes the Menus table; it reads Menus data only through the Menus contract.
- The Menus module clears the flag **only** by handling `MenuPublicationCommitted`, with the conditional update `SET hasUnpublishedChanges = false, publishedChangeSeq = :s CONDITION attribute_exists(PK) AND changeSeq = :s` (a header without `changeSeq` counts as 0). A failed condition means something changed after the snapshot started; the flag stays `true` and nothing else happens. Only PUBLISH can clear the flag; ROLLBACK and UNPUBLISH never clear it.
- Every possible error is on the safe side: the flag may show "unpublished changes" when the content is already live (fixed by the next publish), never the reverse. The flag clears a few seconds after the commit (outbox → SQS → handler); while a job runs, the editor shows the job status.
- **Protected tests (doc 10 §12.2 item 4), kept and extended:** a catalog change during the build leaves the flag `true` after the publish completes (step-controlled worker, not timing); no change during the build clears it; delayed catalog events (after the commit event), duplicate and out-of-order commit events and duplicate catalog events never cause a wrong clear; a draft edit during the build is SUPERSEDED; and a table-driven test runs every ordering of {capture, catalog commit, catalog event handled, publish commit, clear handled} and checks that a live snapshot missing the latest catalog data always leaves the flag `true`. Failure injection at each step stays as listed in §12.2 item 4.

**D5-3 — P17 / U11 → Approved:** no publish approval workflow in MVP-1. Anyone with the `menu.publish` permission publishes directly (FR-MENU-11). A later `PENDING_APPROVAL` state remains possible without redesign.

**D5-4 — ADR-04 (P1, P9) → Accepted:** static guest delivery from S3/CloudFront (no public API in MVP-1, DynamoDB authoritative, every public file a rebuildable projection); separate cookie-less public hostname (X-5); cache-control table per file type; TTL-based manifest refresh (~30 s) with invalidation only on revocation, slug rename, suspension and deletion (PUB-12); malformed QR codes rejected at the edge.

**D5-5 — Published-version retention → Approved (option b); built in slice 8e-7, where a Super Admin sets the age (D8-10)**
- **Retained:** the version referenced by `CURRENT`; the **latest 10** published versions of each menu regardless of age; and **any version published within the last 12 months**. A version becomes eligible for cleanup only when it is **both** outside the latest 10 **and** older than 12 months.
- **Kept after cleanup:** the `VER#n` metadata item (marked `snapshotPurged = true` with the purge date) and the publication audit history (PostgreSQL audit log, its own retention). Purged versions are clearly marked and **rollback to a purged snapshot is not offered**; old versions are never rebuilt from the current catalog.
- **Safety requirements:** never delete the snapshot referenced by `CURRENT`, by any retained `VER#`, or by an active publish/rollback operation (snapshots are content-addressed and can be shared, so deletion requires "no reference"); never clean a menu that has an `ACTIVEJOB`; 7-day grace period before deleting a snapshot object (cached manifests and open guest pages); asynchronous (SQS job), tenant-scoped, retry-safe; never runs for a tenant being deleted (ADR-09 purge handles that). Cleanup must never affect the currently served menu.
- **Deferred:** no cleanup in week 5. Implemented as a later slice (with the week-6 reconciler or the week-8 tenant-deletion work; slice and branch confirmed then). S3 lifecycle rules (expiry of noncurrent object versions, e.g. overwritten manifests and delete markers, doc 09 §4.4) go into the AWS Terraform phase.
- Recorded as a documented decision amending doc 04 §4.1 "Snapshot cleanup" (replacing the undecided "last 50" placeholder); **no new ADR**.

**D5-7 — Tenant-status fencing → Approved (product owner, 2026-12-09)**
- PostgreSQL `tenancy.tenants.status` stays authoritative; `TENANTGUARD` is a projection and is **never the only proof** that a tenant is active.
- A new `status_version` column, increased by a **database trigger** on every status change from any code path, and the trigger writes the `tenancy.tenant_status_changed` outbox row **in the same transaction**. The Publishing handler upserts `TENANTGUARD` only when the incoming `status_version` is newer (old, duplicate and out-of-order events are ignored).
- Publish request: tenant status read **fresh** (not the API's 60-second cache); not active → `403`; unreadable → `503`, no job.
- Commit: Tenancy contract `RunWhileTenantActiveAsync` opens a short PostgreSQL transaction, `SELECT status, status_version … FOR SHARE`, and runs **only the DynamoDB commit** while holding the lock (never snapshot generation or S3 uploads). The commit also checks `TENANTGUARD` (`status = ACTIVE AND statusVersion = :v`), refreshing a missing or older guard from the locked read first. A status change waits for the lock, so a suspension always lands after the commit and then takes the menu down. Not active → FAILED `tenant_not_active`; status unreadable or lock timeout → no commit, retry, then FAILED `tenant_status_unverified`. **Fail closed.**
- Manifest builder: reads tenant and location status fresh from PostgreSQL; not active → "unavailable"; unreadable → no write, location stays dirty, alarm.

**D5-8 — Location authorization → Approved (option a)**
- Gap found 2026-12-09: doc 09 L2 requires location-scope checks, but Menus applied them only to sold-out (D4-1); location-limited members could edit any menu and assign any location.
- Fixed on a separate branch `week5/menu-location-scope`, **before 5c**: the sold-out rule applies to **every menu-changing endpoint and to location assignment** (all of the menu's locations, and for assignment both the current and the new set, must be within the member's scope), and to **publishing**, which must cover both the draft's locations and the currently live locations. Cross-tenant and location-scope tests added.
- **No-location menus → Tenant-wide (product owner, 2026-12-12; option 1, restated and confirmed):** a menu with no locations is tenant-wide and not accessible to location-limited members for changes.
  - Only unrestricted tenant members can create menus; creating a menu as a location-limited member returns `403`.
  - Only unrestricted tenant members can change a menu with no locations.
  - A location-limited member can change a menu only when **all** of its assigned locations are within their scope (and, for assignment, every requested location too; an empty requested set is outside any scope).
  - The sold-out check (D4-1) follows the same rule.
- **Implementation requirements (product owner, 2026-12-12):** every requested location must belong to the current tenant, checked independently of the member's scope; answer order **404 → 403 → 400 → 409** (menu not found → outside scope → invalid request → stale `draftVersion`); a rejected request has **zero side effects** (no `draftVersion` increment, no audit entry, no data change). Limited to changes: reading menus is not restricted by location scope (not part of D5-8), and no UI changes. Publishing applies the same rule over the draft's and the live locations in slice 5c (protected tests there).

**D5-9 — Manifest dirty marking and build concurrency → Approved (direction 2026-12-09; verified 2026-12-10):** dirty marking is driven by the commit's `MenuPublicationCommitted` outbox event (durable; no crash window between commit and marking; keeps the commit within DynamoDB's 100 actions). `dirtyVersion` is the generation. (1) No takeover while a valid lease exists. (2) The owner detects a newer `dirtyVersion` at its clear and rebuilds it itself. (3) Correctness never relies on cancellation. (4) **The stale-write fence is the S3 conditional `PutObject` (`If-Match` / `If-None-Match`)**; a lease check before the write only saves work. (5) A builder that loses its lease never clears and never touches lease or built fields; it adds 1 to `dirtyVersion` so a rebuild is guaranteed. (6) The eight protected concurrency tests are kept (doc 10 §12.2 item 8). Verification of the AWS documentation, AWSSDK.S3 4.1.4, LocalStack 4.14 and an exhaustive protocol model: doc 04 §4.1. HEAD-then-PUT is not an acceptable fallback; if conditional writes were unavailable in an environment, work stops for a new decision.

**D5-10 — UNCHANGED job status → Approved:** a publish whose snapshot hash, locations and schedule equal `CURRENT` ends as UNCHANGED: no new `VER#`, nothing live changes, the lock is released. The flag is cleared only through the same `changeSeq = sourceChangeSeq` condition (D5-2); if a newer catalog or draft change occurred, it stays `true`.

**D5-11 — Idempotency-Key → Approved:** required on publish requests (`400` without it), 24-hour lifetime. Same key and same request → the existing job, in any state, even after it finished; same key with a different request → `422`. Uniqueness comes from a conditional put of the key item **in the same transaction** as the job, never from DynamoDB TTL (TTL only cleans up; an expired key is treated as absent by its stored expiry time).

**D5-12 — Implementation order:** 5a (`week5/publishing`) → location-scope fix (`week5/menu-location-scope`) → 5b → 5c → 5d → 5e → 5f (`week5/publishing-b` … `-f`); one PR per slice; each branch from the updated `main` after the preceding PR is merged. 5f (minimal admin publishing UI) approved 2026-12-09.

**D5-13 — TENANTGUARD removed; suspension takedown → Approved with a condition (product owner, 2026-12-11)**
Reason (verified against slice 5a code, 2026-12-11): the guard only blocked a bad commit in one case: the fence's PostgreSQL session ended while the DynamoDB commit was in flight (worker crash, database restart, hold-time limit), a suspension committed, **and** its event was projected before the late commit landed. That is a race the guard wins only sometimes, so it adds no guarantee. A throwaway probe against `RunWhileTenantActiveAsync` showed the suspension committing 7 ms after the fence session was terminated, with the fence still reporting success.
- **Removed:** `TENANTGUARD` from D5-7 and from the ADR-10 commit (P9 step 1, PUB-8's guard `ConditionCheck`); the guard projection, its refresh before the commit and "guard deleted last" in the purge. The F5 intentional upsert for `TENANTGUARD` is obsolete. The commit has 6 fixed actions; the 90-location limit (F4) is unchanged.
- **Kept:** `status_version` + trigger-written `tenancy.tenant_status_changed` (now the takedown trigger); fresh status read at request; `RunWhileTenantActiveAsync` around the DynamoDB commit only; fail closed.
- **Added to the fence (slice 5a, approved 2026-12-11):** outcome `CompletedLockLost` when the session/lock was lost while the action ran (checked on the same session after the action); `TenantFenceLockLostException` when the action also threw. **Neither means the commit failed** — it may have succeeded, possibly after a suspension. The Publishing caller (`TenantFencedCommit`) then requests a tenant status re-check (`RequestTenantStatusRecheckAsync` → `tenancy.tenant_status_changed` with `recheckReason`); if the re-check can't be written, the job stays non-terminal and retries. Lock-holding bound: `idle_in_transaction_session_timeout` 15 s (≥ the commit call budget of 10 s that slice 5c must configure, + 5 s margin), server TCP keepalive 5 s + 2 s × 3, client verify timeout 5 s, lock wait 2 s.
- **Guarantee:** while the lock holds, no commit lands after a suspension; if the lock is lost, the suspension takedown (doc 04 §4.1) removes the menu from public access after the suspension, within event delay + build + CDN max-age, or the reconciler interval if the event is missed.
- **Condition:** the takedown is fully specified (doc 04 §4.1 "Suspension takedown") and **built and tested in slice 5c** with these protected tests (doc 10 §12.2 item 8): (1) a commit completing after PostgreSQL lock loss and after the suspension; (2) that delayed commit not leaving the menu publicly available after the takedown; (3) a delayed or duplicate suspension event; (4) manifest builder output for suspended tenants; (5) reconciler recovery when the takedown event is missed. If 5c can't deliver this, the guard question is reopened before any publish path ships.
- **TI-6 (late writes after a purge) without the guard:** no commit can start once the tenant is `pending_deletion` (fence: not active); an in-flight commit ends within the hold bound (≤ 15 s); purging starts only after the 30-day grace period and a ≥ 30-minute quiet period, with verification passes after 30 min and 24 h (doc 07 §7.3).

**D5-14 — Snapshot URLs after a suspension → Approved (product owner, 2026-12-11)**
For MVP-1, snapshot files of a suspended tenant stay reachable by anyone who already has their exact URL; the takedown removes access through manifests and QR codes only. Snapshot files are removed by tenant deletion and version retention. Revisit if a suspension must make content unreachable immediately (e.g. legal takedown).
- Suspension makes the menu unavailable through QR codes, manifests and normal navigation. Previously accessed snapshot URLs may remain reachable until tenant deletion or version retention cleanup.
- **Not suitable for immediate legal or content takedowns.** Making content unreachable immediately would need a separate security decision (e.g. CloudFront authorization of snapshot requests or deletion of snapshot objects), which is not part of MVP-1.
- **Not implemented for MVP-1:** no additional CloudFront authorization and no snapshot deletion on suspension.

**D5-15 — Publication-order fencing for clearing "unpublished changes" → Approved (product owner, 2026-12-15)**
Reason (found while planning slice 5b): a delayed PUBLISH or UNCHANGED event from before a ROLLBACK or UNPUBLISH could still clear `hasUnpublishedChanges` (its `changeSeq` condition holds) although the live content no longer equals the draft — an error on the unsafe side, which D5-2 rules out. D5-2 only said that ROLLBACK and UNPUBLISH never clear the flag. `CURRENT.pointerRevision` already orders every publication of a menu (each commit sets `pointerRevision + 1` under `pointerRevision = :expectedRevision`), so it is used as the fence; `changeSeq` keeps its D5-2 meaning.
- `MenuPublicationCommitted` and `MenuPublishUnchanged` carry `pointerRevision`: the commit's new `CURRENT.pointerRevision` (`expectedRevision + 1`), or for UNCHANGED the revision its `ConditionCheck` verified.
- The menu header keeps **`publicationRevision`**: the highest `pointerRevision` the Menus module has applied (missing = 0; only increases; written only by the Menus handler for publication events).
- **PUBLISH and UNCHANGED** clear the flag only if `changeSeq = sourceChangeSeq` **and** `publicationRevision ≤ pointerRevision` (one path: `SET hasUnpublishedChanges = false, publishedChangeSeq = :s, publicationRevision = :rev`).
- **ROLLBACK and UNPUBLISH** set the flag to `true` and raise `publicationRevision`, only if theirs is newer (`publicationRevision < pointerRevision`). They never clear the flag and never change `changeSeq`, `publishedChangeSeq`, `META` or `draftVersion`.
- **`changeSeq` counts source changes only** (draft edits, catalog change events); publication order is `pointerRevision`. Stale publication events after a newer one are ignored, so the result is exact in every order, not only on the safe side.
- **Protected tests:** handler-level cases in slice 5b; the slice-5e every-ordering test is **extended** with ROLLBACK/UNPUBLISH commits and their events at every position (those runs execute once week 6 delivers rollback and unpublish). No coverage is reduced.

**D5-16 — Slice 5b implementation decisions → Approved (product owner, 2026-12-15)**
- **Editor conflicts (R1):** in draft edits, only a failed `META` version condition returns `409`. A `TransactionConflict` (a concurrent header write by the catalog or publication handler) is retried with a fresh read, at most 3 attempts, then `503`.
- **D5-10 in 5b:** the `MenuPublishUnchanged` contract and its handling are built in 5b through the same single clearing path; there is no other way to clear the flag.
- **Consistent read contract** (`IMenuPublishSourceApi`, Menus contracts): Menus owns the read sequence — `META` (v1) → header (`sourceChangeSeq` taken here) → every page of the menu-partition query (its `META` item must equal v1) → `META` (v2); v1 = v2 → found; otherwise retry, at most 3 attempts, then "unstable", never a mixed result.
- `changeSeq = 0` on creation; `MarkUnpublishedAsync` renamed `MarkCatalogChangedAsync`; internal test hooks (query page size, read observer) that are no-ops by default and registered only by tests.
- **Deferred:** `lastPublishedInfo` (slice 5c/5f; the event payloads carry the publish number and job ID).
- **Open points for slice 5c:** snapshot inputs `changeSeq` doesn't track yet — tenant profile (currency, languages, market pack), location time zone, image processing completion. 5c writes the complete snapshot input inventory; each input is either tracked (its owner emits an event; Menus adds 1 to `changeSeq` on affected menus) or resolved outside the snapshot; checked as a production-readiness gate before the pilot environment.

**D5-17 — Suspension takedown split across 5c and 5d → Approved (product owner, 2026-12-17)**
Reason (found while planning slice 5c): takedown tests (2) "the delayed commit doesn't leave the menu publicly available" and (4) "the builder writes *unavailable*" need the manifest builder, which is slice 5d. A minimal builder in 5c would be an unfenced public writer — the D5-9 verification showed that a manifest write without the conditional `If-Match` and the generation check leaves stale final states — and would be discarded in 5d.
- **Slice 5c:** the marking half of the takedown (status-change handler for any tenant status, re-check path, `status_changed_at`, reconciler logic with on-demand runs) with protected tests **(1), (3) and (5)**, checked at the `MANIFEST`-state level.
- **Slice 5d:** tests **(2) and (4)**, together with the generation-fenced manifest builder (D5-9).
- **All five tests stay protected** (doc 10 §12.2 item 8). **No temporary, unfenced public manifest writer** is created.
- **No production publishing capability is enabled until 5d delivers the complete takedown workflow and all five tests pass.** This replaces the wording "built and tested in slice 5c" in D5-13's condition; D5-13's guarantee is unchanged.

**D5-18 — Slice 5c implementation decisions → Approved (product owner, 2026-12-17)**
- **Snapshot schema v1** (doc 06 §6.1): content only, deterministic serialization (sorted keys, culture-invariant, no insignificant whitespace), SHA-256, stored content-addressed (`If-None-Match: *`; `412` = already stored). No `publishNumber`, timestamps or job ID in the content; **locations and schedule are not in the snapshot** — they are compared separately against `CURRENT` (D5-10). **Size limit 500 KB** of serialized content: larger → job FAILED `snapshot_too_large`, never truncated. Where every guest-visible input is represented: doc 06 §6.1 table.
- **Snapshot input inventory (closes the D5-16 open point):** menu draft — tracked (`changeSeq`, 5b); catalog items, variants, modifier groups and their prices — tracked (F3 events); images — publishing fails with `image_unavailable` unless the image is ready, and only ready images can be attached; tenant languages, market pack, location time zone, location and tenant status — **outside the snapshot**, in the manifest, read fresh by the slice-5d builder. **Open production-readiness gap (before the pilot):** deleting an image that a live snapshot uses leaves the live menu pointing at deleted renditions. Not implemented in 5c; options recorded in doc 06 §6.1.
- **Publish request precedence** (doc 04 §4.1; specific to `POST /publish`, separate from D5-8's general order for draft edits): permission `403` → key format `400` → idempotent replay (key exists and unexpired: same user and request → `200` with its job, otherwise `422`) → menu `404` → location scope over the draft's and the live locations, then tenant active (fresh read) `403` (`503` if the status can't be read) → draft version `409 version_conflict` → active job `409 publishing_in_progress` (same type and draft version → `200` with that job). No side effects on any refusal; cross-tenant requests are `404`.
- **Worker lease fencing token:** every claim writes a new random `leaseToken` (not a reusable worker name). Lease renewal, every job update and the final commit or UNCHANGED transaction are conditional on the current token, so an expired worker can never commit after another worker took ownership.
- **Idempotency key for a joined job:** when a request with a new key is answered `200` with an existing active job (same type and draft version), the new key is stored with that job's ID in the same conditional way, so a later retry with that key returns the same job, even after it finished.
- **Reconciler:** the takedown reconciliation logic and its on-demand tests are built in 5c; the five-minute scheduled sweep must be delivered and verified **before the production pilot**.

**D5-19 — Slice 5d: manifest builder, LIVE and tenant deletion → Approved (product owner, 2026-12-18)**

*Approved as proposed in the 5d plan:*
- **(1) How a job becomes LIVE.** Marking a location for a committed job also stores the waiting job on its `MANIFEST`. The builder's clear removes the waiting jobs and enqueues a LIVE check in the same transaction, so the clear is a transaction instead of a single update; its conditions (D5-9) are unchanged.
- **(2) LIVE for a suspended business.** LIVE means "the manifests are up to date", not "guests can see the menu". A commit that lands after a suspension is rebuilt as "unavailable" and its job still becomes LIVE. The admin screen (5f) shows the suspension separately.
- **(3) Manifest format v1** (doc 06 §6.2). An unavailable manifest says only that, with no reason. No live menus = `available` with an empty list.
- **(4) Menu order.** Menus are sorted by `menuId` for stable output only. The order guests see is an **open week-7 question**.
- **(5) Location edits.** Changing a location's time zone or status does not trigger a rebuild in 5d; the trigger comes in week 6 with location deactivation. **Pre-pilot gap** until then: such a manifest stays as it was until the next publish or tenant status event.

*Requirements added by the product owner with the approval:*
- **Several jobs per location.** `MANIFEST.waitingJobs` is a set; one job never overwrites another.
- **Safe tenant deletion.** A job whose manifests will never be built, because its tenant is being deleted, must not stay COMMITTED; a late worker must never re-create purged manifests.
- **All D5-9 protections stay:** conditional S3 writes, generation checks, a unique lease owner value per claim, stale-worker protection, and the atomic clear + LIVE check.

*[D] Implementation decisions made within this approval (doc 04 §4.1):*
- The awaited version is the **exact** generation each marking produced (marking conditional on the generation read before it), stored once on the job. The handler of the commit event runs one LIVE check itself after storing it, for builds that finished earlier.
- COMMITTED → FAILED with the new code **`tenant_deleted`** for a tenant in `deleting`/`deleted`. It only updates the existing job item: no event, nothing created after the purge. The menu itself was committed; the job ends only because no manifest will follow.
- Marking for a job checks in the same transaction that the job is still COMMITTED; LOST requires the `MANIFEST` item to exist. Neither can create an item after the purge.
- A builder that **creates** a manifest (`If-None-Match: *`) stops at its own lease end, because that condition can't tell "never existed" from "purged". A builder that still writes after the purge finds no state at its clear and removes the location's files again (all versions).
- After three failed writes: conflicts → release the lease and enqueue a new message; S3 errors or timeouts → release the lease and let the same message retry, so an outage ends in back-off and the DLQ instead of an endless loop.
- A message that meets a valid lease is hidden for the remaining lease time (`MessageDeferredException`); this counts as a receive.

**Production publishing stays off.** All five takedown tests pass with 5d, which fulfils the D5-17 condition; enabling it is a separate, explicit decision of the product owner.

**D5-20 — Slice 5e: publish-race tests and the catalog index lag → Approved (product owner, 2026-12-19)**
Reason (found while planning slice 5e): the catalog event handler finds the affected menus through GSI1 on the placements (M6), which is **eventually consistent**. A placement the index doesn't show yet means a menu that is not flagged, although its live version is out of date: an error on the unsafe side, which D5-2 rules out. DynamoDB Local updates its indexes at once, so no existing test could show it.

*Approved by the product owner:*
- **(1) Index lag.** A second lookup 60 seconds after the first. One retry must not silently declare an event processed while index coverage is uncertain: retries are durable and idempotent, and missed menus are eventually flagged.
- **(2) Rollback and unpublish.** The ordering tests include **simulated** ROLLBACK and UNPUBLISH commits with the real event handlers. **The requirement of D5-15 stays open until week 6 replaces the simulations with the real commits.** *(Done in slice 6a, 2026-12-20, §1i.)*
- **(3) Failure testing.** Crashes at each of the five publish job steps and of the outbox relay in 5e; the full S3 and DynamoDB fault injection stays in week 6.

*[D] Implementation decisions made within this approval (doc 04 §4.1 "Catalog changes the index doesn't show yet"):*
- **The second lookup doesn't use the index.** It reads the menus' own placements with strongly consistent reads, so a successful check proves that no menu was missed; there is no "still uncertain" result. Anything else is an error and is retried.
- **What it compares.** Before the first lookup the handler reads every menu header and remembers the `changeSeq` of each menu it doesn't mark. The check only looks at menus whose `changeSeq` is still that value. A menu whose counter moved is already safe: a publish that started earlier can't clear the flag, and a later one reads the new catalog data.
- **Idempotent.** Marking a missed menu is conditional on that `changeSeq`, so duplicates and retries change nothing and a new item placed and published within the 60 seconds causes no false alarm.
- **Durable without a table record.** The check is an SQS message with a 60-second delay (`menus.catalog_coverage_check`), sent **before** the catalog event is acknowledged; a crash or failed send brings the event back. This is a deliberate, limited exception to "messages go through the outbox" (ADR-18 §3): there is no state change to keep in step with the message, and the source message persists until the send succeeds. `IDelayedMessageSender` is for message handlers only.
- **Outages.** Transient faults use the normal SQS back-off; after the fifth receive the check starts again as a new message with a 15-minute delay, at most 96 times (about a day) [A]. After that, and for other errors at once, it goes to the DLQ, where it is visible.
- **Tenant status.** The check runs for a suspended tenant too (it may be reactivated) and does nothing for one being deleted.

**Open point (found in 5e, not changed): catalog events of a suspended tenant are dropped.** The worker drops messages of tenants that are not active (a protected test requires it for the catalog handler). An event still in flight when a tenant is suspended is therefore lost, and after a reactivation its menu could show no unpublished changes although it has some. To be decided before the pilot.

**D5-6 — Branches:** documentation on `docs/week5-gate-decisions`, created from `main` at `154a4cd` (includes PR #22); implementation on `week5/publishing`, created after this branch is merged, with the implementation breakdown reviewed before any code.

### 1m. CI decisions (product owner, 2027-01-01)

Approved as a plan in five steps, each its own pull request: (1) parallel jobs and one result, (2) the rule on `main` (set by the product owner in GitHub), (3) nightly workflow, (4) dependency and security scans, (5) a browser test through the whole app.

- **CI-1 — Every test on every pull request.** [S] All current tests, every protected one included, stay on pull requests; a nightly run only adds checks. This keeps D6-19.
- **CI-2 — One required check, "CI result".** [S] It fails if a required job fails or is unexpectedly skipped. [D] It also compares the reports with the full list of backend and browser tests, so a test that no job ran is noticed, and accepts a skipped browser test only for an agreed reason. Only a change of nothing but documents may skip the jobs (`docs/api` counts as code).
- **CI-3 — Same infrastructure.** [S] Testcontainers with PostgreSQL, DynamoDB Local, LocalStack and Keycloak, no AWS, no AI service. [D] The backend tests run in three parts, each with its own containers; the worker tests still run one at a time within a part.
- **CI-4 — Cancelling.** [S] A newer push replaces the run of the same pull request; runs on `main` are never cancelled.
- **CI-5 — Diagnostics.** [S] Reports are available when a job fails. [D] Kept for 7 days: test reports, container logs, browser traces and screenshots. No automatic retries.
- **CI-6 — Whole-app test as the last step** [S], isolated and repeatable. **Security findings** are only reported at first [S].
- **Nightly run (step 3)** [D]: `nightly.yml`, 03:17 UTC and by hand, only adds to CI-1. All backend tests twice, each time in a new random order; every browser test twice, also in the released Chrome and Edge; the loading speed of the standard look and all designs in English and Arabic. xUnit takes the order from a `.uniqueid` file next to the tests (its seed has no effect), so the text shown in the job name repeats a failed order. Security scans: next point.
- **Security checks (step 4)** [D]: `security.yml`, 03:47 UTC and by hand, apart from the nightly tests so that a finding never hides a failed test: packages with known weaknesses (NuGet and npm, with whether they reach a browser) and CodeQL for C#, TypeScript and the workflows. Dependabot proposes updates once a month, in groups, 7 days after a release; nothing is merged by itself. **Already so before:** the .NET build treats warnings as errors, NuGet's audit included, so a newly known weakness in a .NET package stops every build, pull requests too.
- **Reason [D]:** the browser job had reached its limit of 20 minutes (both runs of PR #67 were stopped there), and pull requests could be merged before the tests had finished.

### 1l. Menu Builder decisions (product owner, 2026-12-27)

Claude reviewed the product owner's two briefs and the template reference pack and proposed a plan; the product owner **approved it in writing** with the decisions below. A MenuX-controlled design layer on top of the existing menus: catalog, menu editing and publishing aren't rewritten. No accepted ADR changes.

- **MB-1 — Timing.** [S] The core Menu Builder (template system, builder screen, preview, publishing, quality check) is a milestone **before AWS**. Menu designs (part of FR-QR-09 and U8) move from phase 2 into it; logos and custom domains stay in phase 2. [S] Final validation (8f) and AWS may move later (C5); quality and protected tests are never reduced. The menu preview (8e-5, FR-MENU-08) is built here.
- **MB-2 — AI Design Studio.** [S] A separate milestone **after AWS**. OpenAI can be considered for the Design Studio only; the Claude API decision for menu import (ADR-15) doesn't change. [D] ADR-08 stays Proposed and is decided when that milestone starts, together with quotas, cost, privacy text and where the key is kept.
- **MB-3 — Eight templates.** [S] Visual: Modern Bistro, Garden Fresh, Rustic Bistro. Classic: Classic Heritage, Modern Minimal, Rustic Vintage, Contemporary Arabic, Dark Elegance. Dark Elegance is Classic, because its reference has no food photos. Coastal Fresh is deferred until it has a proper reference.
- **MB-4 — Languages.** [S] One language at a time, as in the guest app today; Arabic with proper right-to-left, also for Contemporary Arabic.
- **MB-5 — What an owner can choose.** [S] Only approved templates and options; no own colours, fonts, CSS or HTML. [D] The server checks every save against the list. Allergens, dietary labels, sizes, extras, calories, sold out, the tax note, search and section buttons can't be hidden by a design. A Classic design shows no food photos.
- **MB-6 — Design in the published file.** [D] An optional `design` in the snapshot (doc 06 §6.1): the template, its version, the chosen options and the final colours. The format stays version 1; a menu without a design gives exactly the same file as before. A rollback brings the old design back, because it points to the old file.
- **MB-7 — Versions.** [D] A released template version never changes its options or colours; a new look is a new version. The guest app keeps every version that a published or restorable menu uses.
- **Withdrawing a design (2026-12-28).** [S] A design can be taken out of the gallery without harming menus that use it (product owner). [D] `Offered = false` in `MenuDesigns.cs`: new menus can't choose it (the server refuses), a menu saved with it can keep and edit it until another design is saved, and everything published or restorable stays. An entry is never deleted from the list. All eight designs are offered.
- **Protection of released files (2026-12-28).** [D] `scripts/released-styles.test.mjs` (in CI) pins the stylesheet of every released design with its drawings, and of every font combination. Shared rules in `styles.scss` aren't pinned: a correction there reaches all designs, and the browser tests check it.
- **MB-8 — Preview.** [S] Uses the same rendering as the published page. [D] The guest app itself in a frame, fed by the same snapshot builder; nothing is stored or made public.
- **MB-9 — Limits.** [S] The 150 KB first visit (doc 04 §6.2.1) stays mandatory, and the design's colours must work under the strict Content-Security-Policy.
- **MB-10 — Order.** [S] First only **Classic Heritage**, from choosing it to restoring it (`builder/classic-heritage`), in English and Arabic. Then one Visual design, the full builder screen, the other designs one at a time, and the quality check of all eight. [S] **Pull requests (2026-12-27):** Garden Fresh alone (the first design with photos); then the four text designs together (Modern Minimal, Rustic Vintage, Contemporary Arabic, Dark Elegance); then the other two photo designs together (Rustic Bistro, Modern Bistro). The builder screen has its own, right after Garden Fresh. Each design is still built, shown and checked on its own. Modern Bistro has no reference picture, so a proposal comes first.

**Implementation details of the Classic Heritage foundation** (2026-12-27) [D]; values marked [A] are assumptions:

- **The list** is in code (`MenuDesigns`, Menus module). Classic Heritage version 1 has three choices [A]: colours (burgundy, olive green), corner decoration (olive branches, none) and prices (plain, dotted line). A test keeps a fingerprint of every released version, so changing one by accident fails; another checks that all colours are readable (WCAG AA).
- **API:** `GET /api/menus/designs`, `PUT /api/menus/{id}/design` (like every menu change: draft version, location scope, audit entry `menu.design_changed`) and `GET /api/menus/{id}/preview`. The server adds the version, always the newest.
- **Preview:** the endpoint returns the snapshot and manifest that a publish would write, plus the problems that would block it; it stores nothing. The guest app has a second build (`npm run build:preview`) that shows them in a frame at `/preview/` of the admin host. A test compares the preview with the published page element by element: place, size, colours, letters.
- **Guest app:** one stylesheet per design version, loaded when a menu needs it. If it is unknown, missing or takes longer than 4 seconds [A], the guest sees the menu in the standard look. The menu list of a location with several menus keeps the standard look [A].
- **Fonts:** the standard fonts now start loading with the menu, not with the loading page, because a design brings its own.
- **Not split:** the menu page stays one component with one stylesheet per design. Garden Fresh, the first Visual design, needed only one more part in the page (the large section photo), so splitting it would only repeat the same page.
- **Open:** native review of the new Arabic texts, and a check on real phones (both before the pilot); old design versions have to be kept as long as a restorable menu uses them (8e-7).

**Implementation details of Garden Fresh** (2026-12-27) [D]; values marked [A] are assumptions:

- **Look** (reference picture "v3"): charcoal header with leaves, gold brush strokes, every second section on a dark panel. Choices [A]: colours (garden green, tomato red), photos (one large per section, or a small one beside each dish), corner decoration (leaves, none).
- **Photos:** the large photo is the section's first dish that has one, with the dish's name below it, so guests know what they see. If it can't be loaded, the next one takes its place; a section without photos is text only. Owners upload rectangular photos, so they get rounded corners instead of the cut-out food in the reference.
- **Colours:** a design with dark areas also has `header`, `panel` and `onDark` in the published file; the readability test covers them.
- **Fonts:** no new package. English headings in Noto Serif 500; Arabic uses Readex Pro only.

**Implementation details of the four text designs** (2026-12-27) [D]; colours and options are assumptions [A]:

- **Modern Minimal:** white space, wide capitals, thin lines; on a computer the section's name stands beside its dishes. Colours sage green, clay, sea blue; decoration colored corners or none.
- **Rustic Vintage:** old paper, a drawn countryside above and (mirrored) below the menu, labels for the sections. Colours brick red, walnut, vine green; decoration countryside or none. One drawing is used twice, because two made the Arabic first visit larger than 150 KB.
- **Contemporary Arabic:** a pointed arch with eight-pointed stars; the menu stands on a light panel. Colours deep teal, midnight blue, pomegranate red; decoration arch or none. [S] One language at a time, not Arabic and English side by side as in the reference picture: two languages beside each other get too small on a phone.
- **Dark Elegance:** always dark, golden capitals between fading lines, a fine double frame. Colours gold, silver, copper; decoration frame or none. The marble cracks of the reference are left out, because they disturb reading.
- **All four:** own drawings, no new package or font file. Arabic text has no wide spacing and no italics, because its letters are joined.
- **Builder screen:** the setting is now called "Decoration". [S] Changing it moves the preview to the top, where the decoration is (on a phone, once the preview is open).

**The two last photo designs** (2026-12-27; Modern Bistro without a reference picture, look approved by the product owner) [D]:

- **Modern Bistro:** a striped awning, the name on a colored sign, dish cards with photos. Every section starts with one large photo; on a tablet it goes across the page, so that it isn't cut to a narrow strip. Colours green, navy, terracotta; photos on cards or small; decoration awning or none.
- **Rustic Bistro:** sections in turn on a colored panel and on paper, with leaf lines and italic headings; on a computer the panel stands beside a wide section. Colours wine red, walnut, navy; photos mixed or beside the dishes; decoration leaves or none.
- **Both:** without photos the layout closes the gaps; the large photo is taken from the section's first dish that has one, and the header takes a different photo where there is one. Own drawings, no new package.
- Checked on a separate test menu: saved, published, one version restored, the other restored again; each time the guest page showed that version's design.

**The builder screen** (2026-12-27; layout approved by the product owner):

- [S] The Design tab has two tabs beside the preview: **Templates** (only the designs, with a filter for photos or text) and **Style** (only the settings of the chosen design). So the settings never move below a growing list of designs.
- [S] Arrows above the preview flip through the designs with the owner's own menu; every setting has a small drawing; "Reset" returns to the design's defaults and "Undo" to the saved design. The bar with Undo and Save stays visible.
- [S] On phones and small tablets, "Edit" and "Preview" at the bottom switch between the choices and the menu.
- [D] Options of a design are kept while the owner looks at others; nothing is stored before Save.
- [S] ~~No font setting for now.~~ Replaced on the same day by the font combinations below.
- [D] A new design needs its texts and, for its look in the gallery, a drawing in `design-pictures.ts`.

**Font combinations** (2026-12-27; combinations, fonts and the four points below approved by the product owner):

| Design | Preselected for a new choice | Second choice |
|---|---|---|
| Modern Bistro | Café Sign (Playfair Display + DM Sans) | Soft Bistro* |
| Garden Fresh | Garden Classic* | Fresh Market (DM Sans) |
| Rustic Bistro | Trattoria (Lora, italic headings) | Country Table* |
| Classic Heritage | Elegant Heritage (Cormorant Garamond + Lora) | Heritage* |
| Modern Minimal | Pure* | Gallery (Playfair Display + DM Sans) |
| Rustic Vintage | Old Paper* | Printing Press (Playfair Display + Noto Serif) |
| Contemporary Arabic | Calligrapher (Cormorant Garamond + DM Sans) | Palace* |
| Dark Elegance | Luxury Editorial (Playfair Display + DM Sans) | Golden Age* |

\* the fonts the design was built with. The new ones use El Messiri and Tajawal for Arabic (Fresh Market only Tajawal; Trattoria and Elegant Heritage only El Messiri).

- [S] Owners choose from their design's combinations only: no font names, addresses or CSS. The server refuses anything else (`design.typography`).
- [S] **1.** This replaces "no font setting for now". **2.** Released designs don't change (MB-7): a combination is a file of its own with its own version, a saved menu without one keeps the design's fonts and its bytes, and a rollback brings the fonts back. **3.** Text sizes stay with the design; a combination sets the font, weight, slant and a size correction. **4.** The cleanup of old versions (8e-7) must also keep the combinations that restorable menus use.
- [S] Left out: Inter for guests (close to DM Sans, almost twice as large), Noto Naskh Arabic and Noto Sans Arabic (about 100 KB for two weights, over the 150 KB limit).
- [D] The list is `MenuTypographies.cs`; the fonts are in `projects/public/src/designs/type`. Tests pin both, so a released combination can't change by accident. If its file can't be loaded, guests see the design's own fonts.
- [S] **Style tab:** one slim row per setting (icon, name, small picture of the current choice, arrow) instead of large cards, after the product owner's picture; the choices open right below the row, one row at a time. [D] Only settings the design really has are shown. Fonts show the owner's own menu name, a dish and its price, in English and Arabic.
- **Open:** native review of the Arabic fonts before the pilot.

### 1k. Week-8 decisions (product owner, 2026-12-25)

Claude proposed a plan with five recommendations; the product owner **approved it in writing**, changed the fourth (D8-4) and named the extra step 8e. No accepted ADR changes. The 30-day grace period (L1) and the retention periods (L2) stay provisional until the legal check.

- **D8-1 — Confirming a deletion.** [S] The owner types the exact business name. [D] The API checks the name too, not only the screen. Requesting and cancelling need the existing owner-only permission `tenant.delete`.
- **D8-2 — Export contents.** [S] One ZIP with the business data as JSON and the original photos. [D] Prepared by the worker, because the API may not list a business's data (doc 09 §4.3). The link works for 24 hours and the file is deleted after 7 days (U13). CSV stays last in the priority order (doc 10 §12.3).
- **D8-3 — Who can export.** [S] Only the owner, also during the 30 days before a deletion. [S] The owner of a suspended business can export too, without requesting a deletion: suspension restricts public access, not the owner's access to their own data (written decision, 2026-12-25). [D] A new owner-only permission `tenant.export`, because the file contains the names and email addresses of the staff.
- **D8-4 — Suspension and deletion are independent.** [S] The owner of a suspended business can request deletion. [S] Cancelling a deletion never reactivates a business that was suspended. [S] The suspension takedown stays as it is (D5-13, D5-14, D5-17).
  - [D] The suspension is stored separately from the deletion request (`suspended_at`, new). `status` stays the one authoritative value that publishing, the takedown and the fence read, and is derived: a business with a deletion request is `pending_deletion`, whether suspended or not; without one it is `suspended` if a suspension is set, otherwise `active`.

    | Before | Action | After |
    |---|---|---|
    | active | request deletion, cancel | active |
    | suspended | request deletion, cancel | **suspended** |
    | deletion requested | suspend, then cancel the deletion | **suspended** |
    | suspended, deletion requested | lift the suspension | deletion requested; a later cancel gives active |

  - [D] The menus stay offline in every state except active. "Unpublished changes" is marked only when the business really becomes active again (D6-12). A suspension neither stops nor extends the 30 days. Once erasing has started (`deleting`), nothing can be cancelled.
  - [D] A suspended or pending business stays read-only; requesting or cancelling a deletion and exporting are the only exceptions.
- **D8-5 — Missing MVP-1 features.** [S] Built as a separate step before the final validation: add staff, business suspension controls, a basic menu preview, a printable QR sheet (PDF, FR-QR-03), and the cleanup of old menu versions (D5-5). [S] The AWS phase starts after the final validation, so it moves back (C5). [D] Order: add staff first. Details that need a decision (for example how staff are added) are asked before 8e; who may suspend is decided in D8-7. Two-step login stays with the AWS login work in week 10.
- **D8-7 — Super Admin and Tenant Deletion Monitor** (product owner, written decision, 2026-12-25). A Super Admin is the "Platform Admin" of doc 03 §1.
  - **Scope.** [S] Part of MVP-1, in 8e. Read-only: a list and a page per business with the overall status, every stage, start and completion times, retries, the next attempt and safe failure codes, refreshed automatically. No retry, start, cancel or other destructive action. Order, 30 days, retries and crash recovery of the deletion stay unchanged. No new DynamoDB table and no second copy of the progress: PostgreSQL stays the only place.
  - **Shared access.** [S] The monitor and the suspension controls use the same Super Admin access. This also answers who may suspend a business: a Super Admin.
  - **Login.** [S] Local development: the normal sign-in plus a list of Super Admins in the database. **Gate: before any real business uses MenuX, the separate staff login and mandatory two-step sign-in (doc 09 §3) must be in place.** [D] The list is filled by an operator command, never by a screen or the API.
  - **Authorization.** [S] Checked on the server for every endpoint. [D] Anyone else gets `404`. A Super Admin gets no access to a business's menus, items or staff through this.
  - **Database access.** [S] The API never gets the worker's login (`menux_platform`). It reads through a separate read-only role and narrow views with only the safe fields. [D] The role (`menux_monitor`) has no BYPASSRLS. Its own read policies show only businesses with a deletion request or a deletion; the raw error (`last_error`), the web address and the lease owner aren't readable.
  - **Super Admin accounts.** [S] Excluded from the deletion of a business. [D] The erase removes the person's membership in that business but keeps the user and the login account.
  - **Completed deletions.** [S] ID, request date, completion date and final status only. The erased name is neither kept nor shown.
  - **Before the 30 days end** [D] there is no job row; the page shows the waiting time from `tenants`. Cancelled requests aren't listed; they stay in the audit log.
  - **Audit.** [R] Opening the list or a business is recorded in the audit log; the automatic refresh isn't.
- **D8-8 — Add staff by email invitation (slice 8e-1)** (product owner, written decision, 2026-12-26).
  - **Flow.** [S] An owner or admin enters an email address and picks a role. The person gets a link by email, signs in or creates an account, and joins only after explicitly accepting. This works for people with and without a MenuX account. Nobody shares or asks for another person's password.
  - **Who may invite.** [S] Owners and admins; only an owner can invite another owner. Checked on the server. [D] An invitation never gives more rights than the inviter has, and this is checked again when it is accepted: if the inviter has lost the right by then, the invitation no longer works.
  - **Locations.** [S] An invitation can name locations; none selected means all locations, as for existing members. [D] Someone limited to some locations can only invite for those (as D5-8). [D] An owner always has all locations.
  - **Role.** [S] Applied when the invitation is accepted.
  - **Link.** [S] Secure and single-use. [D] 32 random bytes; only the SHA-256 hash is stored; the code is never in logs, queue messages or web server addresses. [D] The signed-in, verified email address must be the invited one, so a forwarded link doesn't work for someone else.
  - **Limits.** [S] Valid for 7 days; "Send again" restarts them and stops the old link. At most one email per minute for each invitation and 50 invitations per day for each business.
  - **Duplicates.** [S] One waiting invitation per email address and business; an existing member can't be invited. [D] The inviter is never told whether an address has an account elsewhere.
  - **Remove access.** [S] Part of this slice. The last owner can never be removed; enforced in the transaction, so owners removed at the same moment can't leave a business without one. [D] Only an owner can remove an owner (existing rule for roles).
  - **Email.** [S] Sent by the worker through a new queue `notifications`, so a long export doesn't delay it, with the MailKit package (MIT, checked 2026-12-26). [S] Local emails go only to the test mailbox (Mailpit). Real email is pending AWS (doc 10 §12.7, A11).
  - **Change role.** [S] The role of someone who already joined can be changed on the Staff page (product owner, 2026-12-26; first left out). [D] It applies at once, without an email. Only an owner makes, changes or removes an owner; the last owner keeps the role; a new owner gets all locations; otherwise the locations stay.
  - **Not included.** Changing the locations of an existing member on screen, custom roles, two-step sign-in.
- **D8-10 — Cleanup of old menu versions, set by a Super Admin (slice 8e-7)** (product owner, 2026-12-30). Amends the fixed 12 months of D5-5; its other rules stay.
  - **Settings.** [S] One Super Admin page for all businesses: the age (starts at 12 months, never below 3) and on or off. The live version and the latest 10 versions are always kept, whatever the age. [A] The highest age is 60 months.
  - **Before saving.** [S] The page shows how many versions of how many businesses the change would clean up, and asks. [D] Asked in the page, when the change cleans up more (a lower age, or switching on). The numbers come from the worker's daily check, only as totals, so the API never reads a business's data for them.
  - **History.** [S] Who changed the settings, when, the old and the new values. [D] In the platform audit events, in the same transaction.
  - **Two steps.** [D] (from D5-5) Once a day, versions that are old enough are marked: they stay in the owner's history as "Too old to restore". Their files go 7 days later, unless the live menu or a kept version has the same file. Public photo copies that only they used go with them (D7-10); the owner's photos never do. A longer age doesn't bring marked versions back.
  - **Safety.** [D] Marking is refused while the menu has a job. While files are deleted, the menu's `ACTIVEJOB` lock (type `CLEANUP`) keeps publishes and restores out for that moment; a lock left by a crash is released by the reconciler. Never for a business being deleted. The settings can be read and changed only through database functions that check the Super Admin list.
  - **Designs and fonts** of kept versions aren't affected: released files are never removed (MB-7).
  - **Open:** S3 keeps the bytes of a removed file as an old version until the lifecycle rule of the AWS phase; native review of the Arabic texts.
- **D8-6 — Order of work and branches.** [S] 8a request and cancel (`week8/deletion-request`) → 8b erase → 8c export → 8d admin screens → 8e missing MVP-1 features → 8f final validation. Documentation on `docs/week8-decisions`. Later branch names are confirmed before each part.

| Part | Content |
|---|---|
| 8a | Request and cancel a deletion (API), suspension stored separately, menus offline |
| 8b | Erase order (public files first), checks after 30 minutes and 24 hours, retries with an alarm after 3 failures, login accounts without another business, the platform audit record |
| 8c | Export in the background, download link, removal after 7 days |
| 8d | "Export data" and "Delete business" screens, English and Arabic |
| 8e | The five features of D8-5 and the Deletion Monitor (D8-7), in several pull requests |
| 8f | Crash tests at every erase step, the pre-AWS test list (doc 12 §9.5) and every protected test (doc 10 §12.2) |

**8f results (2026-12-30).** Tests only, no product code changed.
- **Crash at every erase step** (`TenantErasureCrashTests`): the worker dies after each of the 179 changes of an erase (files, items, rows, messages, login accounts; the erase, both checks and the end). A new worker always finishes; nothing is left, one record is written, another business and a shared login keep everything. A deliberately wrong order of deleting login accounts was detected.
- **Pre-AWS list (doc 12 §9.5):** all 15 items have local tests. Three were missing and are new: tokens shaped as Cognito's (item 11, `CognitoTokenTests`), clock changes in the guest app's opening hours (item 13), a lagging index during the erase (item 15).
- **Found for AWS:** sign-out with Cognito (doc 10 §12.7 A13).
- **Full run:** 705 backend tests, 371 admin and 44 guest unit tests, 1,507 browser tests in five browsers (138 skipped on purpose: page size measured once, Safari's Tab setting), first paint 755 ms in English and 783 ms in Arabic (limit 1,500 ms).
- **Not covered, needs people or devices, before the pilot:** real phones, a printed QR code, a screen reader, native review of the Arabic texts, the legal items.

**Scope of 8e after D8-7.** The order after "add staff" is a recommendation [R]; each part is its own pull request, with its branch name confirmed first.

| Part | Content | Open before it starts |
|---|---|---|
| 8e-1 | Add staff by email invitation, remove access (D8-8) | – (decided 2026-12-26) |
| 8e-2 | Super Admin access: the list, the operator command, the server-side check, the exclusion from erasing | – |
| 8e-3 | Suspension controls: suspend and reactivate a business | – (D8-9) |
| 8e-4 | Deletion Monitor: stage times and failure codes, read-only role and views, two endpoints, two screens in English and Arabic | – |
| 8e-5 | Basic menu preview. **Part of the Menu Builder** [S] (product owner, 2026-12-27; §1l MB-1, MB-8), which comes before 8f and AWS | – |
| 8e-6 | Printable QR sheet (PDF) | – |
| 8e-7 | Cleanup of old menu versions (D5-5). On hold from 2026-12-27 until the Menu Builder was built | – (D8-10, 2026-12-30) |
- **D8-9 — Suspension reason (slice 8e-3)** (product owner, written decision, 2026-12-26).
  - **Required.** [S] A Super Admin must enter a reason before suspending a business. It is stored in the audit history with who suspended the business and when.
  - **Internal.** [S] Only Super Admins can read it. It is never exposed through an owner-facing API. Owners and staff see only: "Your business has been suspended. Please contact MenuX Support for assistance."
  - **History.** [S] The audit history is preserved.
  - **After permanent deletion.** [S] (product owner, 2026-12-27) The text of the reason is erased, because it can contain personal details; who suspended the business, when, and the business ID are kept. [D] It is erased with the business's own audit entries, so it is checked twice and retried like every other stage (migration `audit/0006`; the worker can only remove this one text, not change an event).

**Impact of D8-7 on the deletion code** [D]:
- **Four new columns** in `tenant_deletion_module_status`: `started_at` (first claim), `last_failed_at`, `last_failure_code` and `total_failures`. The worker sets them in the updates it already makes, so there are no extra steps. `failures` (in a row) and `attempts` (every claim, checks included) keep their meaning.
- **Failure codes** are a short fixed list (for example `storage_unavailable`, `login_service_unavailable`, `timeout`, `unexpected`). They stay after a later success; `last_error` is still cleared.
- **The identity erase** skips users on the Super Admin list. This is the only change to what is erased.
- **Derived, not stored:** the 30-day wait, the 30-minute pause, "finishing", and the state of a business. *Stuck* = three failures in a row, an expired lease or an overdue task. A completed stage's time is its last update, because a `done` row never changes again.
- **Limits:** stages are the modules, so public files, QR files and snapshots appear together under `publishing`. A stage that ran before the migration shows no start time. If the worker is down, nothing is updated; the page then shows overdue tasks as stuck.
- **8c** adds the export files to the erase; the monitor shows them under the stage that erases them.
- **Suspending** needs a write path of its own, designed in 8e-3: neither the read-only role nor the worker's login may be used for it.

**Tests of D8-7** [D]: every Super Admin endpoint refuses owners, staff and signed-out users; the read-only role can't write, read `last_error` or see a business without a deletion; a Super Admin's account survives the deletion of their business; the raw error never appears in a response; the existing deletion tests pass unchanged.

**Implementation details of slice 8a** (2026-12-25) [D]: `PUT /api/tenant/deletion` with the business name and `DELETE /api/tenant/deletion`. The name must match exactly, capitals and spaces included; only different encodings of the same letter are treated as equal. Asking twice doesn't start the 30 days over; cancelling without a request does nothing. An overdue request can still be cancelled until erasing has started, then the answer is `409 deletion_started`, and the database refuses any way back. An owner limited to some locations can't delete the business. Both steps are in the audit log. `GET /api/tenant` shows `suspended` and the deletion dates. The menus go offline and come back through the existing status event; a database trigger derives `status` from the two dates (migration `tenancy/0009`).

**Implementation details of slice 8b** (2026-12-25) [D]:
- **Order:** Publishing (public files, QR and route files) finishes its first erase before any other module starts. If it keeps failing, the others wait and the alarm is raised.
- **Checks:** 30 minutes after a module is empty, then 24 hours after that clean check. Anything found, a failure or a crash starts the checks over; only two clean checks finish a module.
- **Failures:** stored in the module row and retried by the supervisor, not by SQS: after 5 minutes, doubling up to 6 hours [A]. A timeout counts as a failure. From the third failure in a row, each one raises the alarm (metric `menux.tenant_deletion.modules_failing` and an error log; a real alarm comes with the AWS phase). Retries never stop. A task lost in a crash is sent again.
- **Login accounts:** deleted at the identity provider only if the person belongs to no other business. The account is put on a list in the same transaction that deletes the user, and leaves it only when the provider confirms. Without configured access the erase fails; it never skips the account. Each deletion holds a lock that the first login of the same account also needs: someone who signed in again keeps their account, and a login during the deletion is refused. Keycloak now; Cognito is pending AWS.
- **What stays:** the business row without names, creator and suspension reason, the deletion job, one platform audit event `tenant.deleted` with dates and a count, and who suspended the business and when, without the reason (D8-9). The web address is never given to another business, so old links can't open someone else's menu; only its SHA-256 is kept. A known address can still be compared with that hash (legal check L1/L2). The row's address becomes `deleted:<id>`; no business can choose a `:`, so nobody can take it first. Each business is finished in its own transaction, so one that can't be finished raises the alarm and doesn't hold up the others.
- **Not in 8b:** the exports bucket (it comes with 8c), CDN invalidation (pending AWS), and the crash test at every erase step (8f).

**Implementation details of slice 8e-1** (2026-12-26) [D]:
- **API** (permission `member.manage`): `GET`/`POST /api/invitations`, `POST /api/invitations/{id}/resend`, `DELETE /api/invitations/{id}`, `DELETE /api/members/{membershipId}`. For the invited person, signed in and without a selected business: `POST /api/invitations/view` and `/accept`, with the code in the body. The business comes from the invitation, never from the request.
- **One change at a time.** Inviting, sending again, cancelling, accepting, removing and changing roles take one lock per business, and the caller's rights are read again after it. This keeps the last owner, single use and "one waiting invitation" safe when requests arrive together.
- **Email.** The worker creates the code when it sends, so the code is never in the database or a message. If the mail server's answer is lost, the email is sent again with a new code and only the newest link works. The list shows "Email not sent yet" after 5 minutes [A]; the worker keeps trying as for any queue message. Until the AWS phase only a mail server on the same machine is accepted.
- **Sending again** makes the person who does it the inviter, so the invitation then depends on their rights.
- **The daily limit** counts new invitations in the last 24 hours, cancelled ones included; sending again isn't counted.
- **Removing access** takes effect at once on the server that handles it; with several API servers, another one may still let the person work for up to 60 seconds (the existing membership cache), but changes to staff always use fresh rights. Someone invited again gets the new role only. Removing yourself is possible unless you are the only owner.
- **Suspended or waiting for deletion:** nobody can be invited or join, and emails that wait are dropped; the owner can send the invitation again later.
- **Changing roles** (`PUT /api/members/{id}/roles`) follows the same rules: the lock, fresh rights, the caller's own locations, and no rights the caller doesn't have.
- **Export and erasing:** waiting invitations are in `identity.json`; erasing a business deletes all its invitations.
- **Open before the pilot:** how long an accepted or cancelled invitation keeps the email address (now: until the business is erased).
- **Screens:** "Staff" in the main navigation, and the page behind the link (`/invitation`). The invite form is in the page, in place of the lists, not a pop-up (product owner, 2026-12-26) [S]. The code is after the `#`, so it never reaches a server log; the page removes it from the address and keeps it for that browser tab only, until the person accepted. English and Arabic; the Arabic texts are drafts until the native review.

**Implementation details of slice 8e-2** (Super Admin access, 2026-12-26) [D]:

- **The list** is `identity.platform_admins` (migration `identity/0008`). The application's database login can't read or change it; it can only ask whether the signed-in person is on it (`identity.is_platform_admin`, no argument, active accounts only).
- **Operator command**, run with the schema owner's login, never by the API or the worker: `MenuX.Host.Migrator super-admin add <email>`, `super-admin remove <email>`, `super-admin list`. The person must have signed in to MenuX once. The change and its audit event (`super_admin.added` / `super_admin.removed`, user ID only, no business) are one transaction (migration `audit/0004`).
- **Server check:** `RequireSuperAdmin()` on every address under `/api/platform`; everybody else gets `404`, signed-out users `401`. It asks the database on every request, so removing someone works at once. A test goes through all these addresses and fails if one has no check, so 8e-3 and 8e-4 are covered as soon as they add theirs. The first address is `GET /api/platform/access` (204).
- **No access to businesses:** tenant addresses still need a membership.
- **Erasing a business** removes a Super Admin's membership but keeps the user and the login account; a foreign key also refuses to delete such a user. Someone who is later taken off the list keeps their account, even without a business.
- **Screen:** `GET /api/me` says whether the person is a Super Admin; the account menu shows a label. The pages come with 8e-3 and 8e-4.
- **Unchanged gate:** before any real business uses MenuX, the separate staff login and mandatory two-step sign-in must be in place.

**Implementation details of slice 8e-3** (suspension controls, 2026-12-27) [D]; values marked [A] are assumptions:

- **API**, Super Admins only: `GET /api/platform/businesses` (by name, first 50 [A], search in name and web address), `GET /api/platform/businesses/{id}` (with the history), `POST` and `DELETE /api/platform/businesses/{id}/suspension`. The reason has at most 1000 characters [A]. Reactivating needs no reason.
- **Write path:** three narrow groups of database functions (migrations `tenancy/0012`, `audit/0005`, `identity/0009`). Each checks the Super Admin list itself, so a missing check in the API opens nothing. The API still has neither the worker's login nor a way around tenant isolation (D8-7).
- **Where the reason is:** only in a platform audit event without a business (`tenant.suspended`, `tenant.reactivated`), written in the same transaction as the change. It isn't in the business's row, its audit log, its export, a message or a log line. `tenants.suspended_reason` stays empty.
- **Independent of deletion (D8-4):** a business waiting for its deletion can be suspended and reactivated; neither changes the other. A business that isn't active yet or is being erased can't (`409`).
- **Effect:** the existing status event takes the menus offline or puts them back. The API server that handles the change applies it at once, others within 60 seconds.
- **Super Admin area** (product owner, 2026-12-27) [S]: the Super Admin pages have their own frame in the usual light look, with a lightly tinted top bar, a shield badge instead of the "M", the label "Super Admin" and a menu at the side that opens and closes. [D] On wide screens it shrinks to icons and this is remembered; on phones it slides over the page. Later Super Admin features are added to this menu. The account menu has one entry, "Super Admin area".
- **Screens:** the list "All businesses", and one page per business with the reason form in the page, the reactivate button and the history. English and Arabic; the Arabic texts are drafts until the native review.
- **Owners** can still export their data and request deletion while suspended (D8-3, D8-4), from Home. The link to the export was removed from the notice, because the notice shows only the agreed sentence.

**Implementation details of slice 8e-4** (Tenant Deletion Monitor, 2026-12-27) [D]; values marked [A] are assumptions:

- **API**, Super Admins only and read-only: `GET /api/platform/deletions` (deletions that need attention first, then the open ones, then the latest completed ones; at most 200 [A]) and `GET /api/platform/deletions/{businessId}` (with the stages). A completed deletion shows only the ID, the dates and the status.
- **Database login** `menux_monitor`: read-only, no BYPASSRLS, two views (`deletion_monitor_businesses`, `deletion_monitor_stages`) and only the safe columns. A restrictive policy limits it to businesses with a deletion whatever the session settings are. The API uses it only for this page (`ConnectionStrings:Monitor`). The role is created before the migrations: `infrastructure/local/postgres/02-monitor-role.sh`; for an existing local database run it once (the command is in the file).
- **Worker:** the four new columns are set in the updates it already made. Order, waiting times, retries and crash recovery are unchanged.
- **Failure codes:** `storage_unavailable`, `login_service_unavailable`, `database_unavailable`, `timeout`, `unexpected`. The screen shows a plain sentence for each.
- **Needs attention** = three failures in a row, an expired lease, or a task more than 30 minutes late (two passes of the supervisor [A]); the same for a business whose 30 days are over but whose erasing hasn't started. A stage that only waits for Publishing is never marked.
- **Refresh:** every 15 seconds [A] while the browser tab is visible. If one fails, the last state stays on screen with a message.
- **Audit:** opening the list or a business is recorded (`deletion_monitor.opened`, a platform event with the person and the business ID); the automatic refresh isn't. The server decides which it is: a request that calls itself a refresh is recorded too, unless the same person opened the same page and it has kept refreshing (at most 1 minute apart [A]).
- **Known limit:** if closing a finished deletion fails, the page shows "Finishing" and later "Needs attention", without a failure code; the reason is in the log.

**Implementation details of slice 8e-6** (printable QR sheet as PDF, FR-QR-03, 2026-12-27) [D]; values marked [A] are assumptions:

- **"Download PDF"** in the code's dialog, next to SVG, PNG and Print. One page with one code and the content decided in D6-23: business name, QR code (100 mm), location name; never the code's own name.
- **Paper:** A4 or US Letter. The first choice is the usual paper of the business's country (Unicode CLDR); the member can change it.
- **Made in the browser** from the existing QR image, without a new library, API or stored file. Reason: the browser already joins Arabic letters, orders mixed text and has fonts for other scripts; a PDF made on the server would need a text-shaping library and its own fonts. Trade-off: the names in the file are pictures (600 dots per inch), so they can't be selected or searched.
- **Long names** use two lines, then smaller letters, down to half the size [A]; then they are cut with "…".
- A revoked code gives no PDF: the image is requested again for every download.

**Navigation and roles (2026-12-26)**, agreed with the product owner after trying slice 8e-1 [S]; details [D]:

- **Icons** next to every item of the navigation and the account menu [S]; the home page uses the same ones. The menu editor's tabs have icons too; on a phone all five share one row.
- **Phones and tablets** (up to 1200 px): one slim bar with the logo, the business and a menu button; pages, role, language and sign out are behind the button. Wider screens keep the full bar.
- **Own role:** the account menu shows the person's role in the selected business, and the locations if limited to some. `GET /api/tenant/access` returns the person's own roles, permissions and locations, read fresh.
- **Only what the role allows:** the screens hide pages and buttons a person can't use ("Delete business" and "Export data" only for an owner of the whole business, "Staff" for owners and admins, "Publish" not for editors). Forms someone can't change are shown switched off. Location staff mark items as sold out directly in the menu's list. This is only for clarity: every endpoint checks as before, and if the access can't be read, everything is shown and the API answers.
- **Waiting invitations after sign-in:** shown on the home page and on the list of businesses, with an "Accept and join" button; the emailed link still works. `GET /api/me/invitations` and `POST /api/me/invitations/{id}/accept` find invitations only by the signed-in person's own verified email (database function `identity.my_invitations`, no argument, newest 20) and follow the same checks as the link: one member change at a time, expiry, an active business, and the inviter's current rights.

**How the export works (slice 8c)** [D]; values marked [A] are assumptions:

- **API** (permission `tenant.export`; refused for a member limited to some locations): `POST /api/tenant/exports` asks for an export or returns the one being prepared, `GET /api/tenant/exports` lists the latest ten, `POST /api/tenant/exports/{id}/link` gives a download link for one file. The link works for 24 hours, never longer than the file. Anyone who has the link can use it. Requests and links are in the audit log. All three work while a business is suspended or waiting for its deletion, and are refused once erasing has started.
- **Preparation.** A worker task on the `tenancy` queue. Every module writes its own part; the ZIP is built on disk and stored in the private `exports` bucket. A run ends after 20 minutes [A]; three failed runs [A] end the export as `failed` with an alarm, and the owner can ask again. The owner never sees the internal error.
- **Contents.** `tenancy.json`, `identity.json` (staff: name, email, roles, locations), `catalog.json`, `menus.json`, `publishing.json` (live menus, versions, QR codes), `published-menus/` (every kept version), `media.json`, `photos/` (originals) and a `README.txt`. Left out: MenuX's own records (locks, jobs, retry keys, messages), the smaller photo sizes and the **audit log**. A file that is no longer stored is named in the README instead of failing the export.
- **Removal.** The five-minute sweep deletes files after 7 days, or as soon as a newer export is ready. Erasing the business deletes its export files and rows; an export that finishes after erasing started deletes its own file.
- **Known limits.** The file is not a single moment in time: changes made while it is prepared may be in one part and not in another. A large export can hold up other tasks of the same queue (erasing) for up to 20 minutes; they continue afterwards.
- **Pending AWS** (doc 10 §12.7, A10): the links.

**The screens (slice 8d, 2026-12-26)** [D]:

- **Export data** (`/export-data`): what the file contains, the state of the newest export (read again every 4 seconds while it is prepared) and the download. Every download asks for a new link. An earlier file stays available until a newer one is ready.
- **Delete business** (`/delete-business`): what happens, a link to the export, and the exact name typed by the owner. While the deletion waits: both dates and "Cancel the deletion". Cancelling for a suspended business says that it is still suspended (D8-4).
- **Notice on every page** while a business is suspended, waiting for its deletion or being erased, because everything else is read-only then. It gives no reason for a suspension (D8-9).
- Every member sees the two links on Home; the API decides, and anyone who isn't an owner of the whole business gets a clear message.

### 1j. Week-7 decisions: ADR-05 (product owner, 2026-12-22) and the week-7 plan (2026-12-23)

Claude presented three options for the guest app and recommended A; the product owner **approved option A in writing** with the clarifications below. **ADR-05 changes from Proposed to Accepted** (P2 now also for the guest app).

- **D7-1 — Option A.** [S] A static Angular app on S3 and CloudFront that shows the published menu files in the browser; no page-rendering server.
- **D7-2 — Separate, lightweight build.** [S] The guest app doesn't import admin application code, admin UI libraries or unnecessary dependencies; an automatic check enforces it.
- **D7-3 — Only published static files.** [S] Menu data comes from the existing published files through S3/CloudFront. Guest requests never access PostgreSQL, DynamoDB or the admin APIs.
- **D7-4 — Performance budgets.** [S] The proposed budgets are kept, the 150 KB target must say whether it is compressed, and performance is measured on representative 4G connections. [D] **It is the compressed transfer size**, on a first visit, for everything except images. Definition and measurement: doc 04 §6.2.1. The measurement on a real 4G connection is pending AWS and required before the pilot.
- **D7-5 — English and Arabic from one build**, right-to-left included; no separate deployments. [S]
- **D7-6 — Supported browsers documented and tested**, relevant in-app browsers of camera and messaging apps included. [S] The matrix in doc 04 §6.2.2 is a recommendation [R]; the tests run when the app exists.
- **Revisit.** [S] Option C (pages rendered at publish time) if the performance target fails, or if restaurant-specific search results or rich WhatsApp/social link previews become launch requirements. Option B (a rendering server) stays out of scope unless there is a compelling architectural reason.

**Limits of this approval** [S]: only ADR-05 and these decisions. It doesn't authorize AWS deployment, the region (ADR-17), production publishing or additional week-7 scope, and it reopens no earlier decision.

**Open points at that time, all decided on 2026-12-23 (below):** the order of menus guests see (D5-19 (4)); the price-display policy, including a price override on an item with variants (doc 06 §6.1); how guests' browsers reach the images (doc 06 §6.1); the guest address of a published location without a QR code (D6-20); the reference menu for the budget.

**Week-7 plan, approved by the product owner in writing on 2026-12-23.** Claude proposed answers to six questions; the product owner approved Q1, Q4, Q5 and Q6, changed Q2 and Q3, and then confirmed the four remaining points (nothing open, price conflicts, photos of a suspended business, branch names). No accepted ADR changes.

- **D7-7 — Order of menus.** [S] Menus open now come first, then the closed ones, each group alphabetical [D: by the name shown, in the language shown]. [S] If none is open, the page says "Closed now" and lists the menus by next opening time; guests can still read them. [D] Same opening time: by name; no future opening: last. A location's only menu opens directly, with the notice if it is closed. An order chosen by the owner isn't built.
- **D7-8 — Sizes and menu prices.** [S] Every size shows its own price. A menu-level price on an item with sizes is a **conflict**: never hidden silently, shown in the admin editor, and resolved on purpose by the owner. [S] **Publishing is refused until it is resolved; the live menu stays available.** [D] The API refuses to create such a price; sizes added to an item later create the conflict, and the editor marks it. It is resolved by removing the menu price or the item's sizes. The refusal names the items (`price_conflict`). [S] A hidden item doesn't block publishing, but its conflict must be resolved before the item is visible in a published menu: [D] the editor marks it while hidden too, and every publish checks all visible items, so a publish that would show it is refused. [S] Restoring an old version that contains a conflict is allowed: guests see the size prices, and the restore confirmation clearly explains this (D6-5, D6-8).
- **D7-9 — Tax setting and price note per location** (FR-MENU-12). [S] Each location has a "prices include tax" setting and a price note per language. [S] Nothing is assumed: until the owner chooses, guests see no tax statement. [S] The missing setting is clearly visible in the admin editor, and the owner is told before publishing: [D] the publish confirmation names the locations without a setting; this is a notice, it doesn't block publishing. [D] A missing price note isn't reported, because the note is optional. No default legal text; the wording rules are unverified (L3).
- **D7-10 — Photos.** [S] A photo that isn't published must not be readable by someone who only knows its address; originals stay private; public delivery is controlled. [D] The media bucket stays fully private, resized photos included. After a publish or restore is **committed**, the worker copies that menu's resized photos to the public files, before the manifest points to them; a failed or superseded publish exposes nothing. [S] A public copy is removed only when **no live menu and no retained version that can still be restored** references the photo; [D] retained means D5-5 (the live version, the latest 10, everything under 12 months), so the address of a photo taken off the menu can keep working for a year or longer. [D] A photo the owner deleted can't be restored (D6-4), so only live menus keep its copy. [S] Removing a copy never touches the private original, which follows the existing media rules (kept until the owner deletes the photo or the business is deleted). [D] The reconciler repairs missed copies and removals; deleting the business removes the copies in all versions. Copies already cached by a phone or by CloudFront can remain (invalidation: pending AWS).
- **D7-11 — Photos of a suspended business follow D5-14.** [S] The menu disappears through the manifest; the address of a photo that was already published may keep working until deletion. Like D5-14, not suitable for legal or content takedowns.
- **D7-12 — A location without a QR code has no guest address** until its first code is created. [S] That code also creates the shareable `/m/…` address (D6-20, unchanged).
- **D7-13 — Reference menu for the budget (D7-4).** [S] 60 items in English and Arabic. [D] 8 sections, 15 items with sizes, 10 with extras, a photo on each: `infrastructure/local/demo-data/menu.mjs`. Its snapshot is about 71 KB, about 10 KB compressed with gzip (measured 2026-12-23).
- **D7-14 — Names in the manifest.** [S] Business, location and menu names, with compatibility checks against the snapshot and manifest formats. [D] New optional fields only, `schemaVersion` stays 1 (doc 06 §6.2); snapshot v1 stays byte for byte the same, so checksums, UNCHANGED and rollback keep working. The menu name is the published one, stored with the commit; for menus already live it is read from their snapshot. A new `builtInputs` version makes the reconciler rebuild every existing manifest once; renames and price-note changes trigger a rebuild. An unavailable location still shows no names or notes.
- **D7-15 — Order of work and branches.** [S] All file-format and backend work first and once, then the screens that use it: 7a `week7/guest-files` (names, tax setting and notes, photo copies, conflict rules, shared example files) → 7b `week7/admin-prices` → 7c `week7/guest-app` → 7d `week7/guest-languages-schedules` → 7e `week7/guest-checks`. Local sample data on `chore/local-demo-data` (merged, PR #42). [S] **The iPhone and Android tests and the native Arabic review happen before the pilot**, not in week 7.

**Implementation details of slice 7a** (2026-12-23) [D]: the manifest builder makes the photo copies and the reconciler removes them (doc 04 §4.1); photo files are cached for one day; the price note has at most 300 characters [A] and only the business's languages; the API returns `hasPriceConflict` for each published version, for the restore confirmation in 7b.

**Implementation details of slice 7b** (2026-12-24) [D]: a location without a tax setting is marked in the location list and on its page; Publish asks for confirmation only when an active location of the menu lacks the setting, and names it; other publishes start directly as before. A price conflict is marked on the item, counted above the sections and marked in the item's menu list; its settings offer "Remove menu price" and no field for another price. Items with sizes have no menu-price field. **Shown at the source** (product owner, 2026-12-24) [S]: as soon as an item with a menu price gets sizes, the item page shows that price in a red box saying it will be removed on save; Save asks once more in a dialog that names the menus and prices, then saves the sizes and removes exactly the prices shown; Cancel saves nothing. [D] The item and the menus are saved separately, so a price that can't be removed (no permission, a concurrent edit, a changed price) stays, and the page names its menu; the conflict mark and the publish check remain the safety net. Archived menus are read-only and aren't shown.

**Implementation details of slice 7c** (2026-12-24) [D]: the guest page has two addresses, `/q/{code}` and `/m/{business}/{location}`, and no router; the edge function serves the page for both and refuses other forms. The loading shell is written directly in `index.html`, so Angular's prerendering package isn't needed. It has no inline script and no component styles, for the strict Content-Security-Policy (doc 09). Own pages for an unknown code, a revoked code, an unavailable location, no menu yet, and a menu that couldn't be loaded, with "Try again". **Only `404` means "doesn't exist"**; every other failure says that loading failed. The tax statement and price note are below the menu. Several menus are listed by name; the order by opening time is 7d. The page uses the business's default language until the guest's choice in 7d. Allergens are not shown yet (7d), so this slice alone isn't fit for real guests. The import check (`scripts/check-guest-imports.mjs`, in CI) allows only the app's own files, `@angular/core`, `@angular/platform-browser` and the page's font.

**Guest page design (product owner, 2026-12-24)** [S]: two earlier versions were rejected (generic; not made for each screen size). The page now follows the product owner's two reference pictures: dark photo header with the restaurant's name, photo tiles for the sections, dish cards, and a different layout for phone, tablet and computer. [D] Phone: tiles to swipe, one dish per row, and a bar with section buttons while scrolling. Tablet (from 44rem): two dishes per row. Computer (from 68rem): section list at the side, three dishes per row on wide screens, more on very wide ones. Light, or dark after the phone's setting. Search looks in names and descriptions, in every language of the menu. **The language button moved from 7d to 7c**, because the pictures show it; the choice is remembered on the phone. Fonts, self-hosted: Noto Serif for English headings, Readex Pro for the rest and for Arabic. **In the pictures but not built,** because the published files don't contain it: logo and brand colours (phase 2, FR-QR-09; until then the first letter of the name), phone number, directions and opening hours. The heart for favourites isn't a stated requirement and needs a decision. No backend contract changed.

**Implementation details of slice 7d** (2026-12-24) [D]: opening hours are worked out in the browser from the manifest's schedules and the location's time zone, once a minute, so a page left open follows them. An overnight window belongs to the day it starts on, so it runs on into a closed date; windows that touch count as one. The page says "Open now, until …" or "Closed now, opens …" only for a menu with a schedule; without one, or with a time zone the browser doesn't know, it says nothing about opening. An opening more than a year away isn't announced. **Allergens are always visible on the dish** ("Contains: …"), never behind a tap; dietary tags are labels. A code without a name in this version is shown as it is, never left out. A dish without allergens shows nothing: the files can't tell "none" from "not filled in". **Open for the product owner:** whether guests get a general allergen notice (wording: L3), and whether and how pork, alcohol and halal are shown (FR-CAT-09, pending UAE research; the values are published but not displayed).

**Implementation details of slice 7e** (2026-12-24) [D]: a separate CI job checks the production build of the guest app against example files, without a backend: all pages and both languages in Chromium, WebKit and Firefox, accessibility with axe (WCAG 2.2 AA rules, light and dark), nothing cut off from 320 to 2560 px, keyboard use, blocked storage, a phone in another time zone, download size and speed (doc 04 §6.2.1, §6.2.2). Axe finds only part of the accessibility problems; a check with a real screen reader is still to be done. **Found and fixed:** message pages had no main heading and page landmark; a browser too old for the app, or one that can't load it, showed grey boxes forever and now gets a message after ten seconds; in Safari's engine the language list was white text on a white box.

**Details confirmed by the product owner in writing on 2026-12-23**, before these records were committed: hidden items and restores with a price conflict (D7-8), the missing tax setting (D7-9) and the retention safeguard for public photo copies (D7-10).

**Limits** [S]: accepted architecture decisions stay as they are; no AWS deployment, region or production publishing. Not in this plan: the allergen filter (FR-QR-08) and the draft preview (FR-MENU-08); both stay in the roadmap (C5).

### 1i. Week-6 decisions (product owner, 2026-12-20)
Slice 6a (unpublish and rollback, API) approved by the product owner in writing on 2026-12-20 with all six proposed rules below. **ADR-11 stays Proposed** (QR codes; its decision comes before slice 6e) and production publishing stays off. Already decided before: a rollback restores content, schedule and locations (PUB-7) and leaves the draft alone, so the menu shows "unpublished changes" (D5-15).

- **D6-1 — Two people at once.** A rollback or unpublish is refused with "reload" if what is live changed since the page was opened. The fence is `CURRENT.pointerRevision`, as in D5-15.
- **D6-2 — Permission.** `menu.publish` is needed for every location involved: the live ones **and** those of the old version.
- **D6-3 — What can be rolled back to.** Rolling back to the version that is already live is refused. An offline menu can be rolled back, which puts it live again.
- **D6-4 — Deleted photos.** A rollback is refused if the old version uses a deleted photo; the affected items are named. The check happens before the commit.
- **D6-5 — Old prices and allergens** are allowed, with a warning in the confirmation (admin screen, slice 6b).
- **D6-6 — Archiving.** A live menu, or one with an active publishing job, can't be archived; it must be unpublished first.

*Also required by the product owner:* the existing job, `ACTIVEJOB` lock, tenant fence and commit transaction are reused; a rollback always creates a **new immutable version** and never rewrites history; all protected tests stay.

*[D] Implementation decisions made within this approval (doc 04 §4.1, doc 07 §3.3):*
- The revision is checked three times: when the request is read, inside the request transaction, and inside the commit transaction. The job never tries again on another revision; it ends FAILED `publication_changed`.
- "Already live" also covers another version with the same content, schedule and locations as the live one: guests couldn't tell the difference.
- An unpublish takes a publish number but writes no `VER#` item, so the history lists only contents that can be restored; gaps in the numbers are unpublishes.
- The photo check is the last step before the commit. A photo deleted in the fraction of a second between the check and the commit isn't noticed; deleting a photo that a live menu uses is the existing pre-pilot gap (D5-18).
- A stored snapshot that is missing or doesn't match its checksum ends the job FAILED `version_unavailable`.
- Archiving and publishing are in two tables, so a small guard item (`ARCHIVEGUARD`) decides who comes first (doc 04 §4.1 "Archiving").
- An unpublish works for an archived menu, so one that was archived while live (possible before 6a) can be taken offline.

**Slice 6b (admin screens), approved by the product owner on 2026-12-20:**
- **D6-7 — Version history is its own tab** on the menu page; the publishing panel keeps one answer and one main action.
- **D6-8 — The price and allergen warning (D6-5) always appears** before a restore. The old version isn't compared with today's catalog, so the text says "may be out of date".
- **D6-9 — No preview of an old version** in this slice; it needs a new API and would be a separate task.
- **D6-10 — Archiving never takes a menu offline by itself.** The screen says to take it offline first (D6-6).
- **D6-11 — After a restore the page says "Live: restored version"**, not "Unpublished changes", and "Publish draft" is a quiet button: the page doesn't invite people to undo the restore. It mentions later edits in the draft only if the draft was edited after the restored version was made.
- [D] The restore and take-offline questions send the `pointerRevision` that was on screen when the question opened, so a change made meanwhile is refused (D6-1).

**Slice 6c (reactivation, location changes, scheduled reconciler), approved by the product owner on 2026-12-20:** the reactivation rule and its requirements were given in writing; the plan's three questions were answered "go ahead" with the recommendations.
- **D6-12 — Reactivation marks every menu.** [S] When a business goes from Suspended to Active, every menu of that business gets `hasUnpublishedChanges = true`: catalog change events are dropped while a business isn't active, so a change made then never reached its menus. [S] Only on a real transition (not a re-check or a repeated "active" update), tenant-scoped, safe to retry, recoverable after a partial failure, and **without** changing `draftVersion`, `changeSeq` or `publicationRevision`. [S, Q1] A cancelled deletion (`pending_deletion → active`) counts too; a new business (`pending → active`) doesn't. [D] Tenancy's status trigger records `previous_status`; Menus reads status, version and previous status fresh, marks every menu (flag only, conditional on the menu existing), then writes a `REACTIVATION` record with the version handled. A failure part-way leaves the record older, so the SQS retry and, after the DLQ, the reconciler run the marking again.
- **D6-13 — A build spanning a suspension starts again.** [S, Q2] The publish build notes the business's `status_version` before it reads the draft and the catalog; the fenced commit and the UNCHANGED completion (now fenced too) check it while the status row is locked. If it changed, nothing is committed and the message's retry builds again. Keeps `changeSeq` and the D5-15 rules unchanged.
- **D6-14 — Location and business-profile changes rebuild the public files.** [S, Q3] Deactivating a location keeps it on its menus (doc 04 said it was removed as a draft change; corrected), so reactivating it brings the menus back without a republish. [D] Database triggers write `tenancy.location_changed` (status, time zone) and `tenancy.tenant_profile_changed` (market pack, default language, languages) in the same transaction; Publishing marks the location, or every location, for a rebuild. Each build stores a hash of these inputs (`builtInputs`) so the reconciler can catch a lost event. Closes D5-19 (5).
- **D6-15 — The scheduled reconciler.** [D] Every 5 minutes [A] in the worker, one worker at a time (PostgreSQL advisory lock, skipped otherwise), for **every** business: missed suspensions (the D5-18 takedown check), manifests dirty > 15 min without a lease, COMMITTED jobs waiting > 5 min, REQUESTED/BUILDING jobs stuck > 15 min (new job message; the handler then builds or fails them), menu locks > 15 min whose job finished or is missing, manifests built from outdated inputs (D6-14), and unhandled reactivations (D6-12). Nothing is written for a business being or already deleted. A failing sweep doesn't stop the others. Alarms are log entries and the `menux.reconciler.repairs` / `menux.reconciler.failures` metrics until the AWS phase. Closes the D5-18 requirement "scheduled sweep delivered and verified before the pilot" (verified locally; AWS-only checks pending AWS).

**Slice 6d (failure tests), approved by the product owner on 2026-12-21:** the plan's Q1–Q3 were approved with written clarifications (below, [S]).
- **D6-16 — Published snapshots are stored content, not rebuildable files.** [S] Each version's snapshot exists only in S3; the database can't recreate it, and nothing may claim it can. [S] Bucket versioning on, and verified. [S] The reconciler checks every live menu's snapshot and raises an alarm if one is missing; it never hides an otherwise available menu because of it. [D] The check also reports a snapshot bucket without versioning; alarms are error logs and the metrics `menux.publishing.snapshots_missing` / `menux.publishing.snapshot_versioning_off` until the AWS phase. [R, part of "version recovery where available"] Worker command `restore-snapshots [--business <id>]`: writes back the newest earlier S3 version whose bytes match the recorded checksum, only while the snapshot is absent; if none matches, it names the menu to republish. Locally the provisioner creates the bucket versioned; in AWS Terraform must enable it (weeks 9–12) and the reconciler verifies it.
- **D6-17 — Public-file rebuild.** [S] One-off worker command `rebuild-public-files [--business <id>]`, for all businesses or one; no HTTP endpoint, no admin screen; idempotent and tenant-safe. [D] It marks every location that already has a public file, and the normal builder rewrites it; a location that was never published gets none; suspended businesses stay taken down; a business being or already deleted is skipped (exit code 1 when it was the one requested). Snapshots are not rebuilt (D6-16).
- **D6-18 — The fault matrix.** [S] Failures before a call takes effect and lost responses after it took effect, across the database (DynamoDB, PostgreSQL through the Tenancy contract), S3 and SQS calls of the API and the worker, for publish, rollback, unpublish, public-file build, takedown and reactivation; every case must show guest consistency, no lock left, effect exactly once, correct flags and reconciler recovery. [D] A clean run records the calls and the end state; each case fails one recorded step and must end in the same state. A **step** is a distinct call (host, service, operation, kind of item); a step that repeats (the same build for a second location) is faulted at its first occurrence. Reads get the "before" fault, writes both. The client retries with the same idempotency key, SQS redelivers, the reconciler runs. 2026-12-21 run: 256 cases, all recovered; no product defect found.
- **D6-19 — Test time.** [S] Slow 6c tests optimized first; no test removed, skipped or moved to a nightly run. [D] Queue drains in tests use short polls (integration suite about 19 → 9 min) and the test helper reads a business's items through the TenantIndex instead of scanning the shared table. The matrix takes about 7–10 minutes locally, not the hoped-for three: the local DynamoDB container is the limit, and parallel preparation measured slower. [S] If the backend CI job exceeds about 25 minutes, the integration tests are split into two parallel required jobs.

**Slice 6e (QR codes, backend), approved by the product owner on 2026-12-21:** the requirements were given in writing; the two open questions (shared rate-limit counters, permanent uniqueness) were answered in writing, and **ADR-11 was explicitly changed from Proposed to Accepted** with these decisions. 6f builds the admin screens; no public menu pages (week 7, ADR-05 separate); production publishing stays off.
- **D6-20 — QR codes and route files.** [S] 22 characters from a cryptographically secure generator (16 random bytes, base64url: 128 bits); a code identifies a **location**, a location has any number of codes with a short owner-chosen name (1–40 characters, no control characters [D]); no menu-specific or table-ordering codes. [S] `qr.manage` and the location scope for creating and revoking; every member can view the list and print a code. [S] Revoking is permanent: the public file `data/qr/{code}.json` becomes `{"status":"revoked"}`; there is no undo; a revoked code can't be printed (`409 qr_revoked`) [D]. [S] A deactivated location keeps its codes and they work again on reactivation with nothing to redo; a suspension doesn't rewrite QR files (they point to the location manifest, which the takedown makes "unavailable"); deleting a business removes its QR and route items and files. [S] SVG and PNG are generated on request (QRCoder, error correction Q, 4-module quiet zone), no print files stored; encoded address `{PublicSite:BaseUrl}/q/{code}`. [D] Publishing owns `QR#{code}` and `ROUTE#{tenantSlug}#{locationSlug}` in its table, global keys tagged with the business and written only through `DynamoItemWriter`, which now also refuses to change a global item of another business. Creating takes a required `Idempotency-Key` (8–64 characters, 24 h; `201` new, `200` replay, `422 idempotency_key_reused` for other content); revoking an already revoked code answers `200` with nothing changed. Each change raises the item's `revision` and writes an outbox message in the same transaction; the worker writes the public file, then clears the pending mark only if the revision is unchanged, so an older write never wins; the reconciler re-requests one pending over 15 minutes; `rebuild-public-files` also rebuilds QR and route files. [D] A route file is created with a location's first code (a published location without codes has none yet: week 7 decides the guest address). [D] Creating codes at a deactivated location is allowed.
- **D6-21 — Admin API limits.** [S] 300 requests per user per minute, 1,000 per business per minute, 100 new codes per business per hour; `429` with `Retry-After` (seconds to the end of the window) and code `rate_limited`. [S] Shared counters in PostgreSQL (`ratelimit.counters`, owned by the infrastructure building block), one atomic `INSERT … ON CONFLICT DO UPDATE` per request for all its windows, so several API instances enforce one limit; fixed windows [D]. [S] Expired windows are deleted by a worker sweep in the scheduled reconciler. [D] Every `/api` request of a signed-in user counts, refused ones included: the per-user limit is counted as soon as the user is known, before the business header is checked, so a malformed or foreign business (`400`, `404`) uses the quota too (found by the security review, 2026-12-21); the business limit is counted after membership is confirmed; the code limit is counted after the permission check (a member without `qr.manage` uses none of it), and a replayed create counts. [D] A failing counter store fails the request (fail closed). Limits are settings (`RateLimits`), the values above the defaults.
- **D6-22 — Codes are never issued twice.** [S] A permanent registry `publishing.qr_code_hashes` holds the SHA-256 of every code ever issued; never the code, never the business. [S] A new code is reserved there atomically (`INSERT … ON CONFLICT DO NOTHING`) before it is used; a code already in the registry is discarded and another drawn (at most 5 attempts [D]). [S] The registry survives revocation and business deletion (the business purge doesn't touch it). [D] The application role may only insert; no role reads or deletes it at run time. Publishing now owns one PostgreSQL table besides its DynamoDB table, because `DynamoItemWriter` can't write an item without a business tag.
- **D6-23 — QR admin screens (slice 6f).** Plan approved by the product owner on 2026-12-22 ("let's go and implement") with its three recommendations. [S] **PDF:** the browser's Print (which can save as PDF) for now; a real PDF print sheet (FR-QR-03) stays an **open item**, the requirement is unchanged. [S] **Print sheet:** the QR code, the business name and the location name only; the code's own name is internal and never printed. [S] **Test address:** a visible warning while a code's address opens only on the local computer or network. [D] One page per location, `/locations/{id}/qr-codes`; active codes first, revoked ones in a closed group; everyone can view and print, a refused change shows the API's reason; an unanswered create is repeated with the same `Idempotency-Key`.

**Closed by slice 6a:** the open requirement of D5-15 and D5-20 (2): the every-ordering tests run with the real rollback and unpublish commits.

### 1g. Week-4 gate decisions (product owner, 2026-12-06)

Restated by Claude and confirmed by the product owner **exactly as written** below. Not changed: C1 for the remaining P-items, ADR-05 (Proposed), ADR-10, ADR-11, ADR-17, F2, legal items L1–L7.

**D4-1 — P15 / U6 → Approved as written**
- Weekly schedules and date-range overrides (e.g., Ramadan, holidays) are in MVP-1.
- The sold-out flag lives on the placement and becomes visible to guests at the next publish. Real-time sold-out (FR-MENU-07) stays in phase 2.

**D4-2 — P2 → Approved for the admin app**
- Static Angular application rendered in the browser, runtime `en`/`ar` UI dictionaries, right-to-left support from day one.
- **ADR-05 (public app hosting) stays Proposed**; the public guest app decision stays open until week 7. *(Decided 2026-12-22, §1j.)*

**D4-3 — T9 → Approved (option A)**
- The API returns `version` with each editable item and takes it back on save; a failed version check returns `409 Conflict` with an error code.
- The admin app shows "changed by someone else" and reloads the latest version with one click, preserving the editor's unsaved values to re-apply. No automatic merge.

**D4-4 — F4 → Approved:** maximum 90 locations per menu (technical limit: the publish commit transaction must stay within DynamoDB's 100 actions).

**D4-5 — Wider week-4 UI scope → Approved**
- Application shell (sign-in, business selection, navigation), catalog item screens, modifier-group screens, image upload with the missing-image state, and the menu editor.
- The timeline extension is accepted under C5; no scope and no protected tests are cut.

**D4-6 — Schedule rules → Approved**
- (a) Times are in the location's time zone (`locations.timezone`).
- (b) Overnight windows are allowed (e.g., 22:00–02:00).
- (c) A date-range override replaces the weekly schedule for those dates and can mark the menu closed or give custom hours.
- (d) A menu with no schedule is always available.

**D4-7 — Branches:** documentation on `docs/week4-gate-decisions`, implementation on `week4/menu-authoring`, both created from the updated `main` after all week-3 PRs were merged (`main` at `f630cb6`, CI green).

**D4-8 — Week-4 slice (f): Locations screen → Approved (product owner, 2026-12-07)**
- Scope addition to D4-5, closing a UI gap: MVP-1 includes multiple locations (ADR-13) and the backend has existed since week 2, but no admin screen was scheduled. Branch `week4/locations-ui`.
- Scope: locations list (name, type, time zone, currency, active/inactive), create, edit, deactivate with an in-page confirmation and reactivate (supported by the existing `PUT /api/locations/{id}` `status`); English and Arabic with right-to-left layout; loading, empty, validation and error states. Locations are never physically deleted.
- Uses the existing API unchanged; no backend change in this slice. Authorization stays as it is (`location.manage` for create/update, location-limited members see only their locations); a location-limited administrator is told that a new location may not appear in their list, and no access is granted automatically.
- Location type: UI options Restaurant, Hotel, Café, Shop, Other and Not set (translated); the backend contract stays free text and unknown existing values are kept and shown as stored. Time zone: searchable IANA list, preselected from the browser's time zone and always changeable (the browser's zone is not assumed to be the location's); *product owner 2026-12-08:* a MenuX combobox with a fixed-height scrolling panel replaces the browser's full-height suggestion list (current UTC offsets, "Suggested" group from the browser's zone and zones of the business's other locations, keyboard and screen-reader support). Slug: suggested from the name, editable and validated against the API rules on creation, read-only afterwards, with a note that it is used in guest-facing links; Arabic names do not block entering a Latin slug. Currency shown read-only (one currency per tenant).
- The menu editor's Locations tab shows an "Inactive" chip; menu-location assignment behaviour is unchanged. Preventing inactive locations from serving published menus stays week-6 publishing work.
- Not included: publishing, QR codes. The timeline extension is accepted under C5; no scope and no protected tests are cut; no decision or ADR status changed.

### 1f. Week-3 closing decisions (product owner, 2026-12-06)

Stated by the product owner in writing on 2026-12-06, after a written proposal for each. Not changed: C1 for the remaining P-items, ADR-17 (Proposed), ADR-10 (Proposed), legal items L1–L7.

**D3-6 — F3 → Approved (option A, with the proposed refinements)**
- No DynamoDB Streams in MVP-1. DynamoDB modules publish integration events as `OUTBOX` items written in the same `TransactWriteItems` operation as the corresponding state change, then relayed to the SQS `events` queue.
- Initial events: `ItemChanged` (create and update), `ItemArchived` (archive and restore), `ModifierGroupChanged`.
- Menu Authoring consumes these events and sets `hasUnpublishedChanges = true` for existing affected menus.
- Catalog must not call Menu Authoring directly. Events are tenant-scoped and safe under duplicate and out-of-order delivery. The handler must not create menu records. Tenant purge operations must not emit events. Events for inactive tenants are dropped. Image changes don't generate these events.
- *Clarified by the product owner 2026-12-06 (week 4 slice 2 review):* (1) image upload, processing, rendition generation and deletion emit no catalog events; attaching or replacing an image on a catalog item is an item edit and emits `ItemChanged`; guests see the new image only after the next publish. (2) Creating, updating, archiving or restoring a modifier group emits `ModifierGroupChanged`; if no catalog item uses the group, no menu is affected. (3) The event handler changes only `hasUnpublishedChanges`; it must not change the menu version (`META`/`draftVersion`) or cause unnecessary `409` conflicts.
- **The publish race must be resolved in week 5 under ADR-10**, with a protected test proving that a catalog change occurring during publishing can't have its unpublished-change indication cleared by the publish completion (doc 10 §12.2 item 4).

**D3-7 — T10 → Approved:** presigned `POST` for direct browser-to-S3 uploads in the AWS phase, with backend authorization and post-upload verification (doc 11 C.2 T10). Local development keeps the presigned `PUT` until then.

**D3-8 — Upload policy confirmed:** 10 MB maximum per original image; JPEG, PNG and WebP; the original is preserved (private, never served); the two approved WebP renditions, 400 px and 1200 px wide, never upscaled (no-upscaling decided the same day). Storage quota enforcement stays disabled (FR-MEDIA-04 seam; no limit values until the SaaS plans are decided).

**D3-9 — Market-pack values stay assumptions:** the UAE allergen codes, the dietary codes and the halal values remain assumptions requiring verification (L3). They must not be represented as legally verified.

*Also decided on 2026-12-06 and recorded where they apply:* FR-MEDIA-04 as an entitlement seam without limits (doc 07 §3.5); image deletion allowed while an item references it (option A, doc 07 §3.1); renditions never upscaled (doc 07 §3.5).

### 1c. Decision gates by week (from the 2026-11-21 decision list)

| Before week | Decisions needed first (each answered separately) |
|-------------|---------------------------------------------------|
| 2 | **Decided 2026-11-21 (§1d):** C5 roadmap weeks 2–12; ADR-06 (P3, P11); ADR-18 rewritten to SQS via outbox relay (supersedes P8, F1); P13/U4; P16/U7 |
| 3 | **Decided 2026-12-02 (§1e):** ADR-09 (P5, TI-1…13, F5); C4 + ADR-19 (US pilot → UAE launch, market packs — F6, F7); P12/U3; P14/U5; U10. **ADR-17 stays Proposed** (region decision: see the "Pilot" row) |
| 4 | **Decided 2026-12-06 (§1g):** P15/U6 (schedules + date overrides, sold-out via publish); P2 for the admin app (ADR-05 itself stays Proposed); T9; F4; wider week-4 UI scope; schedule rules. **F3 decided 2026-12-06 (§1f).** Slice (f) Locations screen added 2026-12-07 (D4-8). |
| 5 | **Decided 2026-12-09 (§1h):** ADR-10 accepted (P6, PUB-1…14, F4) with the `changeSeq` publish-race mechanism (D5-2); P17/U11 (no approval workflow); ADR-04 accepted (static guest path, manifest TTL — P1, P9); version retention option (b), implementation deferred (D5-5) |
| 6 | **Decided 2026-12-21 (§1i D6-20…D6-22):** ADR-11 accepted (QR, rate limits, alarm-only blocking — P7, P10) |
| 7 | **ADR-05 decided 2026-12-22 (§1j):** accepted, option A (P2). **Week-7 plan approved 2026-12-23 (§1j):** D7-7…D7-15 |
| 9 | Test deployments in `us-east-1` (decided 2026-11-21, doc 10 §12.6); G2 pilot-account choice (recommended by then) |
| Pilot | **ADR-17 region decision, before the pilot environment** (§12.5 phase A; informed by the week-1 feasibility check and current AWS status); §12.5 schedule; G1–G12 checklist; each residual risk E-3a…E-3e accepted separately (doc 04 §5.3); success measures CM1–CM6 |
| Phase 2 | ADR-08, ADR-15 |

## 2. Requires your explicit confirmation

None of these blocks week-1 foundation work (W1, §1b). Each is needed only by the later work listed in §1c.

| # | Decision | Options / default | Needed by | Why it blocks |
|---|----------|-------------------|-----------|---------------|
| C1 | **Formal approval** of P1–P21 | Approve all / list exceptions, or decide item by item | Not needed for week 1. Each part is needed by the week listed in §1c (from week 2); all of it before the Rev 0.3 baseline is published | Turns proposals into the baseline |
| C2 | ~~U12 weekly hours~~ | **Answered: ~20 h/week** → P20 | — | — |
| C3 | ~~U12 learning priorities~~ | **Answered** → P20 | — | — |
| C4 | ~~**Markets**~~ | **Answered 2026-12-02 (§1e, D3-2):** pilot/validation = United States; target commercial launch = UAE. The region (`me-central-1` proposed) stays open under ADR-17: decision before the pilot environment | Not needed for week 1 (the `me-central-1` check is a week-1 task under W2). Markets and market packs before week 3; region before the pilot environment (§1c) | Region, data residency, languages, currency, allergen scheme, legal tracks |
| C5 | ~~Roadmap doc 10 §12~~ | **Answered 2026-11-21: weeks 2–12 approved as written** (§1d). The §12.5 pilot schedule is still decided before the pilot (§1c) | — | — |

## 3. Requires legal or market research

| # | Topic | Provisional default | Depends on |
|---|-------|---------------------|-----------|
| L1 | **U13 tenant deletion grace period** | **30 days**, cancellable; public menus offline immediately (provisional, kept) | Legal review, C4 |
| L2 | U13 retention periods (audit, AI usage, exports, backups, logs) | Doc 12 §6 U13 table | Legal review, C4 |
| L3 | Food information: **US pilot** (FDA nine as tenant-entered; state/local notices where pilot venues operate) and **UAE launch** (GSO allergen list; Dubai Municipality / ADAFSA menu rules; halal, pork and alcohol labelling; VAT-inclusive display; Arabic requirements) | Market packs; canonical allergen codes; optional halal/pork/alcohol fields | C4 |
| L4 | Accessibility expectations (US pilot, UAE) | WCAG 2.2 AA including RTL (NFR-ACC-01) | C4 |
| L5 | Privacy: **US pilot** (pilot terms, privacy notice, state-law applicability, UAE storage disclosure) and **UAE launch** (PDPL and executive regulations, DIFC/ADGM if applicable, cross-border transfers, Arabic notices); sub-processor register | `me-central-1`; no guest personal data in MVP-1 | C4 |
| L6 | Third-party licences: image library, QR library | MIT-licensed choices preferred | Week-1 verification (technical, no legal advice needed unless a commercial licence applies) |
| L7 | Market check: languages and currencies (US pilot: English, USD; UAE: Arabic + English, AED) | Up to 5 languages per menu (P14) | C4 |

These don't block weeks 1–8 (local development), except that L3 should be known before catalogue fields are finalized in week 3, if possible.

## 4. Technical changes to apply after approval

Drafted into docs 01–11 on 2026-11-21 as proposals (Rev 0.3 draft); they become the baseline only after C1, C4 and C5 are confirmed. Each change removes the matching "⚠ Sign-off review" note.

| Area | Changes | Documents |
|------|---------|-----------|
| Publishing | ACTIVEJOB lock + `JOB#{ulid}` (PUB-1); FIFO dedup ID per location (PUB-2); serialized pointer writes + `liveDraftVersion` (PUB-3); header edits bump META (PUB-4); MANIFEST state items (PUB-5); UNPUBLISH + location deactivation (PUB-6); full-state `VER#` + rollback + snapshot cleanup grace (PUB-7); tenant guard (PUB-8); poller-only dispatch (PUB-9); lease heartbeat (PUB-10); `MenuPublicationCommitted` (PUB-11); TTL-only manifests (PUB-12); single work-index shard (PUB-14) | 04 §4.1, 05 §4, 06 §4–6, 07 §3.3 |
| TenantIndex | No-upsert writer + `if_not_exists` tagging (TI-1); single `DynamoItemWriter` (TI-2); full-table coverage scan (TI-3); media table + outbox/inbox tagging (TI-4); no downstream events from purges (TI-5; restated 2026-12-02 for ADR-18: no Streams, handlers skip non-active tenants); guard + verification delays (TI-6); key character rules (TI-7); resume/retry semantics (TI-9); supervisor (TI-10); S3 versions + layout (TI-11); identity and other stores (TI-12); bulk pacing (TI-13) | 07 §1, §3, §7; 06 §9; 09 §4.3–4.4 |
| Cross-doc | X-1 media table · X-2 `idp_issuer`/`idp_subject` · X-3 S3 layout · X-4 `SUG#` · X-5 two hostnames · X-6 TENANT_SK wording · X-7 dispatch · X-9 FR-MENU-07 · X-10 retention | 02, 04, 05, 06, 07, 08, 09 |
| Public app / edge | Runtime UI dictionaries; in-app browser matrix; public-project dependency rule; cache-control table; CloudFront Function format check; WAF `us-east-1`; alarm-only miss detection | 04 §4.2, §6.2; 09 §4.6 |
| Identity | BFF cookie session; provider-neutral identity; token contract tests | 04 §6.5, 08 §4.2, 09 §3 |
| AI | AI inputs at `t/{tenantId}/ai-inputs/` (30-day lifecycle); no allergen inference; structured outputs; per-tenant concurrency 1 | 04 §4.4, 09 §6 |
| Product defaults | U3–U7, U11 into requirements; FR-TEN, FR-CAT, FR-MENU, FR-AI priorities; MVP-1 scope (doc 12 §8) into the PRD | 01, 02, 03 |
| Register | ADR-04/05/06/08/09/10/11/15 → Accepted only after approval (currently Proposed); U-items resolved; Part C reduced to the remaining items | 11 |
| Roadmap | Doc 10 §12 replaces §5 (if C5 approved); §11 kept as history | 10 |
| MVP-1 scope | AI menu import and Claude API → phase 2 (P19); learning priorities (P20); protected tests (P21) | 01 §10, 02 FR-AI, 12 §8 (note), 11 ADR-15 |
| Housekeeping | Revision history Rev 0.3 (approved); `progress.md`; `CLAUDE.md` gate line | README, root files |

## 5. Implementation kickoff checklist (draft — superseded by the checklist in doc 14 §6)

- [x] Week-1 start decided (W1–W3, §1b); C1 and C5 remain open and gate later weeks (§1c)
- [x] Week-2 gate decided 2026-11-21 (§1d): C5, ADR-06, ADR-18 (SQS), U4, U7
- [ ] `git init`, `.gitignore`, first commit of `docs/`
- [ ] Version verification recorded in `docs/architecture/versions.md` (.NET 10 SDK, Npgsql, PostgreSQL major on RDS, Angular major, Node LTS, AWS SDK, Terraform, LocalStack features incl. S3 conditional writes, Keycloak)
- [ ] Image and QR library licences checked (L6)
- [ ] .NET 10 solution skeleton: hosts (Api, Worker), BuildingBlocks, module projects, architecture tests
- [ ] `docker compose` stack: PostgreSQL, DynamoDB Local, LocalStack (S3, SQS), Keycloak realm with two test tenants, Mailpit
- [ ] CI (build + test) on GitHub Actions
- [ ] Angular workspace: `admin` and `public` projects, with the dependency rule
- [ ] AWS account hardening (root MFA, IAM Identity Center user), budget alarms, Terraform state bucket (no running resources)
- [ ] Protected test list (doc 10 §12.2) added to the test plan and CI as required checks

Phase-2 preparation (optional, no effort budgeted in the 12 weeks):
- [ ] Collect ~20 real food menus for the future AI evaluation set
- [ ] Anthropic API key with a spend limit (only when phase 2 starts)
