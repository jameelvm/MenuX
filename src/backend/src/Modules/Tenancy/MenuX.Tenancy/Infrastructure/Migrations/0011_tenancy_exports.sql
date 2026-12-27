-- Slice 8c (D8-2, D8-3; doc 07 §7.4): exports of a business's data. Runs as menux_owner.
-- The ZIP is kept in the exports bucket under t/{tenant_id}/exports/{id}/{attempts}.zip and deleted at expires_at; the row stays
-- as 'expired' until the business itself is erased.
CREATE TABLE tenancy.tenant_exports (
    tenant_id       uuid        NOT NULL REFERENCES tenancy.tenants (id),
    id              uuid        NOT NULL,
    requested_by    uuid        NULL,   -- Identity user ID, no cross-schema FK
    status          text        NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'running', 'ready', 'failed', 'expired')),
    requested_at    timestamptz NOT NULL DEFAULT now(),
    completed_at    timestamptz NULL,
    expires_at      timestamptz NULL,   -- when the file is deleted
    size_bytes      bigint      NULL,
    attempts        integer     NOT NULL DEFAULT 0,
    next_attempt_at timestamptz NULL,   -- from then on the sweep sends the task again
    lease_owner     text        NULL,
    lease_until     timestamptz NULL,
    last_error      text        NULL,
    updated_at      timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    CHECK (status <> 'ready' OR (completed_at IS NOT NULL AND expires_at IS NOT NULL))
);
-- One export at a time per business.
CREATE UNIQUE INDEX tenant_exports_open ON tenancy.tenant_exports (tenant_id) WHERE status IN ('pending', 'running');
CREATE INDEX tenant_exports_work ON tenancy.tenant_exports (status, next_attempt_at) WHERE status IN ('pending', 'running', 'ready');

-- The app role asks for an export and reads its state, never the raw error or the lease.
GRANT INSERT (tenant_id, id, requested_by, next_attempt_at) ON tenancy.tenant_exports TO menux_app;
GRANT SELECT (tenant_id, id, status, requested_at, completed_at, expires_at, size_bytes, attempts) ON tenancy.tenant_exports TO menux_app;
GRANT SELECT, UPDATE, DELETE ON tenancy.tenant_exports TO menux_platform;

ALTER TABLE tenancy.tenant_exports ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenancy.tenant_exports FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON tenancy.tenant_exports
    USING (tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid);
