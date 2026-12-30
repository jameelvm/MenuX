# 08 — PostgreSQL Entity Relationship Design

Tags: [S] stated · [D] derived · [A] assumption · [R] recommendation
**Revision 0.3 (DRAFT, pending approval — doc 13):** `home_region`, `market_pack`, `locations.price_display` (draft 2026-11-21); provider-neutral identity (X-2); `tenants.plan_key` (U7); deletion-module leases (TI-10); retention per U13 (provisional); `ai` schema in phase 2.
Revision 0.2: ordering/payments out of MVP-1 (design kept, schemas not created); PostgreSQL version verified at environment preparation; multiple locations accepted; tenant deletion tracking tables added.

---

## 1. Scope of PostgreSQL
| Schema | Module | Status |
|--------|--------|--------|
| `tenancy` | Tenancy & Org | Needed regardless [D] |
| `identity` | Identity & Access | Needed regardless [D] |
| `billing` | Subscription Billing | **Deferred beyond MVP-1** (U7, approved 2026-11-21; Stripe later). MVP-1 uses `tenants.plan_key` + static limits in configuration; the plan keys used now become `billing.plans.key` values later. |
| `ordering` | Ordering | **Out of MVP-1 (Rev 0.2, ADR-12).** Design kept; schema not created until that phase. |
| `payments` | Payments | **Out of MVP-1 (Rev 0.2, ADR-12).** Design kept; schema not created until that phase. |
| `ai` | AI usage ledger | **Phase 2** (created with AI menu import) |
| `audit` | Audit | Needed regardless [D] |
| `<module>.outbox`, `<module>.inbox` | Messaging | Needed regardless [R] |

## 2. Conventions [R]
- **PostgreSQL version:** the latest major supported by **both** Amazon RDS and the Npgsql EF Core provider for .NET 10. This is **verified when preparing the implementation environment** (doc 10 §3), not fixed here. The same major runs locally in Docker.
- Primary keys: `uuid` (UUIDv7, sortable by time, generated in the app) named `id`.
- **Every tenant-owned table has `tenant_id uuid NOT NULL`**, and foreign keys between tenant-owned tables are **composite `(tenant_id, id)`**, so a row can't reference another tenant's row even if the app has a bug.
- [D] (week 2, 2026-11-22) **No foreign keys across module schemas** (doc 05 §3 rule 2): e.g. `identity.memberships.tenant_id` and `identity.membership_locations.location_id` hold Tenancy IDs as plain values, validated through the Tenancy contract. Composite FKs apply within a schema.
- [D] **Migrations are SQL-first** (embedded scripts per module, applied by `MenuX.Host.Migrator` as `menux_owner`, recorded with checksums in `migrations.applied_scripts`); EF Core maps the tables but doesn't generate migrations, because grants and RLS policies are SQL anyway.
- Money: `bigint` **minor units** + `char(3)` ISO-4217 currency. Never `float`; `numeric` is acceptable but minor units avoid rounding ambiguity.
- Timestamps: `timestamptz`, UTC. Venue local time is computed from `locations.timezone`.
- `created_at`, `updated_at`, `row_version` (`xmin` or explicit int for EF Core concurrency).
- Soft delete only where business-needed (`deleted_at`); financial records are **never deleted**. They are anonymized instead.
- **Row-Level Security** enabled on all tenant tables (doc 09 §4.2).
- Status fields: `text` + `CHECK` constraint (easier migrations than PG enums).

## 3. ERD

```mermaid
erDiagram
  TENANTS ||--o{ LOCATIONS : has
  TENANTS ||--o{ MEMBERSHIPS : has
  USERS ||--o{ MEMBERSHIPS : has
  MEMBERSHIPS ||--o{ MEMBERSHIP_ROLES : has
  ROLES ||--o{ MEMBERSHIP_ROLES : grants
  ROLES ||--o{ ROLE_PERMISSIONS : has
  MEMBERSHIPS ||--o{ MEMBERSHIP_LOCATIONS : "scoped to"
  LOCATIONS ||--o{ MEMBERSHIP_LOCATIONS : ""
  TENANTS ||--o{ INVITATIONS : has
  TENANTS ||--|| SUBSCRIPTIONS : has
  PLANS ||--o{ SUBSCRIPTIONS : "priced by"
  PLANS ||--o{ PLAN_ENTITLEMENTS : defines
  TENANTS ||--o{ ENTITLEMENT_OVERRIDES : has
  SUBSCRIPTIONS ||--o{ BILLING_INVOICES : bills
  TENANTS ||--o{ AI_USAGE : meters

  LOCATIONS ||--o{ DINING_TABLES : "has (if table QR)"
  LOCATIONS ||--o{ ORDERS : receives
  DINING_TABLES ||--o{ ORDERS : "placed at"
  ORDERS ||--|{ ORDER_LINES : contains
  ORDER_LINES ||--o{ ORDER_LINE_MODIFIERS : has
  ORDERS ||--o{ ORDER_STATUS_HISTORY : tracks
  ORDERS ||--o{ PAYMENTS : "paid by"
  PAYMENTS ||--o{ REFUNDS : has
  PAYMENTS ||--o{ LEDGER_ENTRIES : posts
  REFUNDS ||--o{ LEDGER_ENTRIES : posts
  TENANTS ||--o{ PSP_ACCOUNTS : "connects"
  PSP_WEBHOOK_EVENTS }o--|| TENANTS : "for"

  TENANTS ||--o{ AUDIT_EVENTS : logs
  TENANTS ||--o{ TENANT_DELETION_JOBS : "deleted via"
  TENANT_DELETION_JOBS ||--|{ TENANT_DELETION_MODULE_STATUS : tracks
```

## 4. Tables

### 4.1 `tenancy`
**tenants**
| Column | Type | Notes |
|--------|------|-------|
| id | uuid PK | |
| slug | citext UNIQUE | public URL part; reserved words blocked |
| legal_name | text | |
| display_name | text | |
| business_type | text CHECK (restaurant, hotel, cafe, shop, other) | [S] segments |
| country_code | char(2) | selects the default market pack (pilot `US`, target `AE`) |
| default_currency | char(3) | |
| default_language | text (BCP-47) | |
| supported_languages | text[] | default + up to 4 (U5); Arabic and English supported end to end |
| status | text CHECK (pending, active, suspended, pending_deletion, deleting, deleted) | authoritative tenant status (D5-7) |
| status_version | bigint NOT NULL DEFAULT 0 | [D] 2026-12-09 (D5-7): increased by a trigger on every status change, from any code path; the same trigger writes the `tenancy.tenant_status_changed` outbox row in that transaction. Read with `FOR SHARE` around the publish commit (`RunWhileTenantActiveAsync`). [D] 2026-12-10 (migration 0005): a new tenant starts at 1 with its own event; direct writes to the column are ignored (the BEFORE trigger owns it); the event goes to queue `events` with `{tenantId, status, statusVersion}`, written by a SECURITY DEFINER function owned by `menux_rls_definer` |
| plan_key | text NOT NULL DEFAULT 'pilot' | static plan limits from configuration (U7, approved 2026-11-21). When billing is introduced, `plan_key` matches `billing.plans.key` and `billing.subscriptions` links tenant ↔ plan (§4.3) |
| market_pack | text NOT NULL | e.g., `us-pilot`, `ae` (ADR-19, accepted 2026-12-02) |
| home_region | text NOT NULL | AWS region holding the tenant's data (ADR-17, draft) |
| subscription_status | text NOT NULL DEFAULT 'none' CHECK (none, trialing, active, past_due, canceled) | [D] 2026-11-23: commercial-state mirror for billing readiness; values follow `billing.subscriptions`; updated by the future billing module. **Rules pending** (U7) |
| trial_ends_at | timestamptz NULL | [D] 2026-11-23: trial end, set by the future billing rules; no duration assumed |
| created_by | uuid NULL | [D] the user who created the tenant (Identity ID; no cross-schema FK) |
| suspended_at | timestamptz NULL | [D] 2026-12-25 (D8-4, migration 0009): set while a suspension applies, also during a deletion request. The BEFORE trigger derives `status` from it and `deletion_requested_at` (deletion requested → `pending_deletion`, otherwise suspended → `suspended`, otherwise `active`); from `deleting` only `deleted` can follow. The status event fires however the status changed |
| suspended_reason | text NULL | Not used: owners can read their own row. The internal reason is in a platform audit event (D8-9) |
| deletion_requested_at | timestamptz NULL | grace period |
| created_at / updated_at | timestamptz | |

**locations**: a tenant can have **multiple locations** (accepted, Rev 0.2, ADR-13). Hotel outlets are locations; no hierarchy above the tenant in MVP-1 (U4, Rev 0.3).
| Column | Type | Notes |
|--------|------|-------|
| id | uuid | PK (tenant_id, id) |
| tenant_id | uuid FK → tenants | |
| slug | citext | UNIQUE (tenant_id, slug) |
| name | text | |
| location_type | text NULL | e.g., restaurant, bar, room_service (hotel outlets) [A] |
| timezone | text (IANA) | needed for schedules |
| address | jsonb | |
| currency | char(3) | defaults from tenant |
| price_display | jsonb | `{taxInclusive?, note?: {language: text}}`; default `{}` = nothing chosen; note max. 300 characters [A] (FR-MENU-12, D7-9; UAE VAT display to verify) |
| status | text CHECK (active, inactive) | |
| ordering_enabled | boolean | [A] |

**tenant_settings** (1:1, jsonb for low-churn configuration such as branding, allergen scheme) and **feature_flags** (tenant_id, key, value, updated_by).

**tenant_deletion_jobs** (Rev 0.2; orchestrates doc 07 §7.3)
| Column | Type | Notes |
|--------|------|-------|
| id | uuid PK | |
| tenant_id | uuid | **No cascading FK.** The row outlives the tenant's data as evidence of deletion. |
| requested_by | uuid NULL | [D] nullable until the owner request flow exists (week-2 skeleton, migration `tenancy/0003`) |
| requested_at, grace_until | timestamptz | grace period 30 days (provisional, pending legal review; U13) |
| status | text CHECK (scheduled, purging, completed, failed, canceled) | |
| completed_at | timestamptz NULL | |

**retired_slugs** ([D] 2026-12-25, migration 0010): `slug_hash` (SHA-256, PK), `retired_at`. Web addresses of deleted businesses, never issued again; no link to the business. A trigger on `tenants` refuses them like an address in use. The app role has no access.

**identity.account_deletions** ([D] 2026-12-25, migration `identity/0004`): `tenant_id`, `idp_issuer`, `idp_subject`. Login accounts still to be deleted at the identity provider; rows leave when it confirms. Platform role only.

**identity.platform_admins** ([D] 2026-12-26, migration `identity/0008`, D8-7): `user_id` (PK, FK to users without cascade), `added_at`. The Super Admins. Changed only by the operator command (`set_platform_admin`, owner role); the app role can only check the signed-in user (`is_platform_admin()`). The identity erase skips these users.

**tenant_exports** ([D] 2026-12-25, migration 0011; D8-2): PK (`tenant_id`, `id`), `requested_by`, `status` CHECK (pending, running, ready, failed, expired), `requested_at`, `completed_at`, `expires_at`, `size_bytes`, `attempts`, `next_attempt_at`, `lease_owner`, `lease_until`, `last_error`. At most one pending or running export per business (partial unique index). RLS forced; the app role can't read the error or the lease. Rows are deleted with the business.

**tenant_deletion_module_status**
| Column | Type | Notes |
|--------|------|-------|
| job_id | uuid FK → tenant_deletion_jobs | PK (job_id, module) |
| module | text | catalog, menus, publishing, media, ai, identity, ... |
| status | text CHECK (pending, running, verifying, done, failed) | Claimed by the worker that receives the module's SQS task (conditional update + lease; ADR-18) |
| lease_owner, lease_until | text, timestamptz NULL | Crash recovery: an expired lease can be reclaimed |
| attempts, next_attempt_at | int, timestamptz | Every claim is counted; when the supervisor sends the next task |
| failures | int | [D] 2026-12-25 (migration 0010): failures in a row, reset by a run that succeeds; retry with a growing delay, alarm from the third |
| verify_stage | smallint (0–2) | [D] 2026-12-25 (migration 0010): 0 = first erase not finished, 1 = waiting for the 30-minute check, 2 = waiting for the 24-hour check |
| verify_after | timestamptz NULL | 30-minute and 24-hour verification passes |
| started_at, last_failed_at, last_failure_code, total_failures | timestamptz, timestamptz, text, int | [D] 2026-12-27 (migration 0013): for the Tenant Deletion Monitor, read by `menux_monitor` through the views `deletion_monitor_businesses` and `deletion_monitor_stages`; safe codes only, never the raw error |
| checkpoint | jsonb NULL | e.g., TenantIndex `LastEvaluatedKey` per table |
| items_deleted, objects_deleted | bigint | |
| last_error | text NULL | |
| updated_at | timestamptz | |

These are platform tables. They're accessed by the purge worker's role (which bypasses RLS), not through tenant-scoped sessions. Implemented (week-2 skeleton): forced RLS with no policies, grants to `menux_platform` only; a unique partial index allows one open (`scheduled`/`purging`) job per tenant.

### 4.2 `identity`
| Table | Key columns | Notes |
|-------|-------------|-------|
| **users** | id, idp_issuer, idp_subject (UNIQUE together), email citext UNIQUE, display_name, status, last_login_at, email_verified_at ([D] 2026-11-23; CHECK: active users must have a verified email) | Global user (one person can belong to several tenants). Provider-neutral (Keycloak locally, Cognito in AWS; X-2). No passwords stored. On tenant deletion the user and IdP identity are deleted only if no other memberships remain. |
| **memberships** | id, tenant_id, user_id, status (invited/active/disabled); UNIQUE(tenant_id, user_id) | A user's link to a tenant. "Remove access" (D8-8) sets `disabled` and deletes the roles and locations; a new invitation makes the same row active again |
| **roles** | id, tenant_id NULL (NULL = system role), key, name | System roles: owner, admin, editor, staff |
| **role_permissions** | role_id, permission_key | e.g., `menu.publish`, `order.refund` |
| **membership_roles** | membership_id, role_id | |
| **membership_locations** | membership_id, location_id | Empty = all locations |
| **invitations** | id, tenant_id, email citext, role_id, location_ids (empty = all locations), status (pending/accepted/cancelled), token_hash, send_number, requested_at, sent_at, expires_at, invited_by, accepted_by, accepted_at | D8-8, migration `identity/0006`. Only the SHA-256 of the token is stored; the app role can't read it. One pending row per (tenant, email). Found by token before joining through the narrow function `identity.find_invitation`; `my_invitations()` (migration `identity/0007`) returns the IDs of the session user's own waiting invitations, matched by verified email |
| **outbox** | as `tenancy.outbox`, queue `notifications` only | Email tasks; identifiers only, never an address or token |
| **platform_staff** | user_id, platform_role (support/admin) | Separate identity realm/pool (Keycloak realm locally, Cognito pool in AWS) |
| **support_access_grants** | id, staff_user_id, tenant_id, reason, scope (read/write), expires_at | For "view as tenant" |

Invariant: each active tenant has at least one active owner. Enforced in application logic plus a deferred check.

### 4.3 `billing` [A]
| Table | Key columns | Notes |
|-------|-------------|-------|
| **plans** | id, key, name, interval, price_minor, currency, psp_price_id, active | |
| **plan_entitlements** | plan_id, key, int_value/bool_value | e.g., `max_locations`, `max_menus`, `ai_credits_monthly`, `custom_domain` |
| **subscriptions** | id, tenant_id UNIQUE, plan_id, status (trialing/active/past_due/canceled), current_period_start/end, psp_customer_id, psp_subscription_id | Mirror of PSP state; the PSP is the source of truth for billing |
| **entitlement_overrides** | tenant_id, key, value, reason, expires_at | Sales deals/support |
| **billing_invoices** | id, tenant_id, psp_invoice_id, amount_minor, currency, status, issued_at, pdf_url | Read-only mirror |

### 4.4 `ai`
**ai_usage**: id, tenant_id, user_id, feature (import/describe/translate/...), job_id, model, input_tokens, output_tokens, cache_read_tokens, cost_micros, created_at. Index (tenant_id, created_at). Partitioned monthly if volume warrants.

### 4.5 `ordering` — out of MVP-1 (Rev 0.2); design kept for a later phase
**dining_tables**: id, tenant_id, location_id, label, qr_code (ref to Publishing QR), active.

**orders**
| Column | Type | Notes |
|--------|------|-------|
| id | uuid | PK (tenant_id, id) |
| tenant_id, location_id | uuid | composite FK |
| order_number | text | human-readable, unique per (location_id, business_date) |
| business_date | date | venue-local date |
| channel | text CHECK (dine_in, takeaway, delivery, room_service) | [A] |
| table_id | uuid NULL | |
| status | text CHECK (pending_payment, received, accepted, ready, completed, rejected, canceled) | |
| menu_id, menu_version | text, int | **published snapshot the prices came from** |
| currency | char(3) | |
| subtotal_minor, tax_minor, service_charge_minor, tip_minor, discount_minor, total_minor | bigint | CHECK total = sum of parts |
| tax_mode | text CHECK (inclusive, exclusive) | |
| customer_name / customer_phone | text NULL | **personal data**, minimize; anonymize after retention period |
| guest_token_hash | text | lets the guest view status without logging in |
| idempotency_key | text | UNIQUE (tenant_id, idempotency_key) — protects against double submit |
| placed_at, updated_at | timestamptz | |

**order_lines**: id, tenant_id, order_id, catalog_item_id (text, DynamoDB id: **no FK**), item_name_snapshot, variant_name_snapshot, unit_price_minor, quantity CHECK > 0, tax_rate_bps, line_total_minor, notes.

**order_line_modifiers**: id, tenant_id, order_line_id, modifier_group_name_snapshot, option_name_snapshot, price_delta_minor, quantity.

**order_status_history**: id, tenant_id, order_id, from_status, to_status, actor_type (guest/staff/system), actor_id, reason, at.

### 4.6 `payments` — out of MVP-1 (Rev 0.2); design kept for a later phase
| Table | Key columns | Notes |
|-------|-------------|-------|
| **psp_accounts** | tenant_id, provider, external_account_id, status, capabilities | Connected account (marketplace model) |
| **payments** | id, tenant_id, order_id, provider, provider_payment_id UNIQUE, amount_minor, currency, status (requires_action/authorized/captured/failed/canceled), captured_at | No card data ever |
| **refunds** | id, tenant_id, payment_id, provider_refund_id UNIQUE, amount_minor, reason, status, requested_by | CHECK sum(refunds) ≤ captured (enforced in a transaction with row lock on payment) |
| **ledger_entries** | id, tenant_id, entry_group_id, account (e.g., `guest_receivable`, `tenant_payable`, `platform_fee`, `psp_fee`), direction (debit/credit), amount_minor, currency, source_type, source_id, occurred_at | **Append-only**; each entry_group sums to zero (double-entry). UPDATE/DELETE revoked. |
| **psp_webhook_events** | id, provider, provider_event_id UNIQUE, type, payload jsonb, received_at, processed_at, error | Deduplication + replay |

Open: is the platform the merchant of record or a marketplace facilitator? Do platform fees apply per order? This decides whether a full ledger is needed or the PSP's records are enough. **Don't build the ledger until this is answered.**

### 4.7 `audit`
**audit_events** (partitioned by month on `occurred_at`): id, tenant_id NULL (NULL = platform-level), actor_type (user/staff/system/support), actor_id, action (`menu.published`, `member.role_changed`, `support.access_granted`, ...), target_type, target_id, ip, user_agent, correlation_id, metadata jsonb, occurred_at. Super Admin events (D8-9, migration `audit/0005`) have no tenant_id and actor_type `staff`; they are written and read only through functions that check the Super Admin list, so a business never sees them. Erasing a business removes the text of its suspension reasons and keeps the events (`audit/0006`).
Retention: 1 year hot (proposed), then exported to S3 (Object Lock for tamper evidence). App role has INSERT only.

### 4.7a `publishing` and `ratelimit` (slice 6e, 2026-12-21)
- **publishing.qr_code_hashes** (D6-22): code_hash bytea PK (SHA-256 of the code, 32 bytes), reserved_at. Permanent registry of every QR code ever issued; no tenant column, so no RLS: it holds nothing about a business. `menux_app` may only INSERT (`ON CONFLICT DO NOTHING`); no role reads, updates or deletes it at run time; the business purge doesn't touch it. Owned by Publishing, whose other data is in DynamoDB.
- **publishing.version_cleanup_settings** (D8-10): one row: enabled, age_months (3–60), row_version, last_run_at. **publishing.version_cleanup_counts**: age_months PK, versions, businesses (totals only). No business data, so no RLS; the app role reaches them only through two functions that check the Super Admin list; the worker reads the settings and writes the counts.
- **ratelimit.counters** (D6-21): bucket text (`user:{id}`, `business:{id}`, `qr-create:{id}`), window_start timestamptz, hits int, expires_at; PK (bucket, window_start). Shared admin API counters, one atomic upsert per request. Not tenant data (no RLS): IDs only. `menux_app` SELECT/INSERT/UPDATE; `menux_platform` deletes expired rows (worker sweep). Owned by the infrastructure building block.

### 4.8 Messaging (per schema)
- `<schema>.outbox`: id, **queue**, type, **tenant_id NULL**, payload jsonb, occurred_at, published_at NULL, attempts. Partial index on unsent rows. [D] week 2: `queue` routes the message and `tenant_id` becomes the SQS `tenantId` attribute without parsing the payload. `menux_app` may only INSERT, and only for the selected tenant (RLS `WITH CHECK`); the relay (`menux_platform`) reads and marks rows.
- `<schema>.inbox` (processed messages): message_id, handler, **tenant_id NULL**, processed_at; PK **(message_id, handler)**. [D] week 2: one event can feed several in-process handlers; `tenant_id` lets RLS scope inbox rows like other tenant rows.
- `<schema>.outbox` also has **trace_parent, trace_state** (text NULL; migration `tenancy/0004`, slice 5): the producer span's W3C trace context, copied by the relay into SQS message attributes so the consumer continues the trace. Every new outbox table needs these columns.
- First implemented in `tenancy` (migration `tenancy/0003`); other modules add theirs when they first publish or consume messages.

## 5. Key indexes (initial)
| Table | Index | Purpose |
|-------|-------|---------|
| memberships | (user_id) | "my tenants" at login |
| locations | UNIQUE (tenant_id, slug) | routing |
| orders | (tenant_id, location_id, status, placed_at DESC) | staff order board |
| orders | (tenant_id, location_id, business_date) | daily reports |
| payments | UNIQUE (provider, provider_payment_id) | webhook idempotency |
| ledger_entries | (tenant_id, occurred_at) | reconciliation |
| audit_events | (tenant_id, occurred_at DESC) | tenant audit view |
| ai_usage | (tenant_id, created_at) | quota checks |

## 6. Data lifecycle (U13 — **provisional, pending legal review** L1–L2)
| Data | Retention |
|------|----------|
| Active tenants: audit | 1 year hot, then archive (archive period pending legal review) |
| Deletion grace period | **30 days** (provisional), cancellable by the Owner; public menus offline immediately |
| Deleted tenant: operational data (all stores) | Purged at the end of the grace period (doc 07 §7.3) |
| Deleted tenant: audit events | Deleted with the tenant; a minimal deletion record is kept (`tenant_deletion_jobs`: IDs, dates, counts, no personal data) |
| Deleted tenant: identities | Deleted if the user has no other memberships |
| Exports | Download link 24 h; object deleted after 7 days |
| PITR / backups | 35 days in production, 7 in the learning environment; deleted data expires with them |
| Application logs | 30 days |
| AI usage (phase 2) | Deleted with the tenant |
| Orders/payments/ledger (future) | Statutory retention, customer fields anonymized |
