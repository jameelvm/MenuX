-- Tenancy: transactional outbox/inbox (ADR-18) and the tenant deletion framework skeleton (doc 08 §4.1,
-- doc 07 §7.3; week 2). Runs as menux_owner.
--
-- Roles:
--   menux_app       writes outbox rows for the selected tenant (INSERT only; it can't read the outbox)
--                   and records processed messages in the inbox
--   menux_platform  outbox relay (read + mark sent), deletion supervisor and purge worker (BYPASSRLS)

GRANT USAGE ON SCHEMA tenancy TO menux_platform;

-- Outbox (doc 08 §4.8): a send buffer, not the job queue. [D] queue and tenant_id columns added so the
-- relay can route the message and set the tenantId attribute without parsing the payload.
CREATE TABLE tenancy.outbox (
    id           uuid        PRIMARY KEY,
    queue        text        NOT NULL CHECK (queue IN ('publishing', 'media', 'tenancy', 'events')),
    type         text        NOT NULL,
    tenant_id    uuid        NULL,
    payload      jsonb       NOT NULL,
    occurred_at  timestamptz NOT NULL DEFAULT now(),
    published_at timestamptz NULL,
    attempts     integer     NOT NULL DEFAULT 0
);
CREATE INDEX outbox_unsent ON tenancy.outbox (occurred_at, id) WHERE published_at IS NULL;

GRANT INSERT ON tenancy.outbox TO menux_app;
-- DELETE: the supervisor removes a deleted tenant's sent rows when it finalizes the job.
GRANT SELECT, INSERT, UPDATE, DELETE ON tenancy.outbox TO menux_platform;

-- The application can only add messages for the selected tenant (platform messages come from the platform role).
ALTER TABLE tenancy.outbox ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenancy.outbox FORCE ROW LEVEL SECURITY;
CREATE POLICY app_insert ON tenancy.outbox FOR INSERT TO menux_app
    WITH CHECK (tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid);

-- Inbox (doc 08 §4.8): processed messages per handler, for de-duplicating at-least-once delivery.
-- [D] Primary key (message_id, handler): one event can feed several in-process handlers.
-- [D] tenant_id: the consumer records the message's tenant, so RLS scopes inbox rows like other tenant rows
-- (NULL = platform message, matched only when no tenant is set). Clean-up of old rows comes later.
CREATE TABLE tenancy.inbox (
    message_id   uuid        NOT NULL,
    handler      text        NOT NULL,
    tenant_id    uuid        NULL,
    processed_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (message_id, handler)
);
GRANT SELECT, INSERT ON tenancy.inbox TO menux_app;
GRANT SELECT, INSERT, DELETE ON tenancy.inbox TO menux_platform;

ALTER TABLE tenancy.inbox ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenancy.inbox FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON tenancy.inbox
    USING (tenant_id IS NOT DISTINCT FROM nullif(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id IS NOT DISTINCT FROM nullif(current_setting('app.tenant_id', true), '')::uuid);

-- Deletion jobs (doc 08 §4.1). Platform tables: no access for menux_app.
-- No foreign key to tenants: the row is the minimal evidence of deletion and outlives the tenant's data.
-- [D] requested_by is nullable until the deletion request flow (owner request, cancellation) is built.
CREATE TABLE tenancy.tenant_deletion_jobs (
    id           uuid        PRIMARY KEY,
    tenant_id    uuid        NOT NULL,
    requested_by uuid        NULL,
    requested_at timestamptz NOT NULL,
    grace_until  timestamptz NOT NULL,
    status       text        NOT NULL CHECK (status IN ('scheduled', 'purging', 'completed', 'failed', 'canceled')),
    completed_at timestamptz NULL,
    created_at   timestamptz NOT NULL DEFAULT now(),
    updated_at   timestamptz NOT NULL DEFAULT now()
);
-- At most one open job per tenant.
CREATE UNIQUE INDEX tenant_deletion_jobs_open ON tenancy.tenant_deletion_jobs (tenant_id)
    WHERE status IN ('scheduled', 'purging');

CREATE TABLE tenancy.tenant_deletion_module_status (
    job_id          uuid        NOT NULL REFERENCES tenancy.tenant_deletion_jobs (id),
    module          text        NOT NULL,
    status          text        NOT NULL CHECK (status IN ('pending', 'running', 'verifying', 'done', 'failed')),
    lease_owner     text        NULL,
    lease_until     timestamptz NULL,
    attempts        integer     NOT NULL DEFAULT 0,
    next_attempt_at timestamptz NULL,
    verify_after    timestamptz NULL,
    checkpoint      jsonb       NULL,
    items_deleted   bigint      NOT NULL DEFAULT 0,
    objects_deleted bigint      NOT NULL DEFAULT 0,
    last_error      text        NULL,
    updated_at      timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (job_id, module)
);
CREATE INDEX tenant_deletion_module_status_due ON tenancy.tenant_deletion_module_status (next_attempt_at)
    WHERE status = 'pending';

GRANT SELECT, INSERT, UPDATE ON tenancy.tenant_deletion_jobs, tenancy.tenant_deletion_module_status TO menux_platform;

-- Forced RLS without policies: only the platform role (BYPASSRLS) sees these rows, even if a grant leaked.
ALTER TABLE tenancy.tenant_deletion_jobs ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenancy.tenant_deletion_jobs FORCE ROW LEVEL SECURITY;
ALTER TABLE tenancy.tenant_deletion_module_status ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenancy.tenant_deletion_module_status FORCE ROW LEVEL SECURITY;

-- Platform access to tenant data for the deletion supervisor (status changes) and the tenancy purge.
GRANT SELECT, UPDATE ON tenancy.tenants TO menux_platform;
GRANT SELECT, DELETE ON tenancy.locations TO menux_platform;
