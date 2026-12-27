-- Slice 8e-4 (D8-7): Tenant Deletion Monitor. Runs as menux_owner.
DO $$ BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'menux_monitor') THEN
        RAISE EXCEPTION 'The role menux_monitor is missing. Create it first: infrastructure/local/postgres/02-monitor-role.sh';
    END IF;
END $$;

-- Written by the worker in the updates it already makes. A stage that ran before this migration has no start time.
-- last_failure_code: a short fixed list (PurgeFailureCodes), kept after a later success. Never the raw error.
ALTER TABLE tenancy.tenant_deletion_module_status
    ADD COLUMN started_at        timestamptz NULL,
    ADD COLUMN last_failed_at    timestamptz NULL,
    ADD COLUMN last_failure_code text        NULL,
    ADD COLUMN total_failures    integer     NOT NULL DEFAULT 0;

-- Only the safe columns: not the raw error, the lease owner or the web address.
GRANT USAGE ON SCHEMA tenancy TO menux_monitor;
GRANT SELECT (id, display_name, status, deletion_requested_at) ON tenancy.tenants TO menux_monitor;
GRANT SELECT (id, tenant_id, requested_at, grace_until, status, completed_at, created_at) ON tenancy.tenant_deletion_jobs TO menux_monitor;
GRANT SELECT (job_id, module, status, verify_stage, verify_after, lease_until, next_attempt_at, failures, total_failures,
              started_at, last_failed_at, last_failure_code, updated_at)
    ON tenancy.tenant_deletion_module_status TO menux_monitor;

-- Restrictive: the other policies of this table can't widen it, whatever the session settings are.
CREATE POLICY deletion_monitor ON tenancy.tenants FOR SELECT TO menux_monitor USING (true);
CREATE POLICY deletion_monitor_only ON tenancy.tenants AS RESTRICTIVE FOR SELECT TO menux_monitor
    USING (status IN ('pending_deletion', 'deleting', 'deleted'));
CREATE POLICY deletion_monitor ON tenancy.tenant_deletion_jobs FOR SELECT TO menux_monitor USING (true);
CREATE POLICY deletion_monitor ON tenancy.tenant_deletion_module_status FOR SELECT TO menux_monitor USING (true);

-- security_invoker: the grants and policies above apply to whoever reads the views.
CREATE VIEW tenancy.deletion_monitor_businesses WITH (security_invoker = true) AS
    SELECT t.id AS tenant_id, nullif(t.display_name, '') AS display_name, t.status,
           coalesce(j.requested_at, t.deletion_requested_at) AS requested_at,
           j.id AS job_id, j.grace_until, j.created_at AS started_at, j.completed_at
    FROM tenancy.tenants t
    LEFT JOIN tenancy.tenant_deletion_jobs j ON j.tenant_id = t.id AND j.status IN ('purging', 'completed');

-- A completed deletion shows only its dates (D8-7), so its stages aren't here.
CREATE VIEW tenancy.deletion_monitor_stages WITH (security_invoker = true) AS
    SELECT j.tenant_id, ms.module, ms.status, ms.verify_stage, ms.verify_after, ms.lease_until, ms.next_attempt_at,
           ms.failures, ms.total_failures, ms.started_at, ms.last_failed_at, ms.last_failure_code, ms.updated_at
    FROM tenancy.tenant_deletion_module_status ms
    JOIN tenancy.tenant_deletion_jobs j ON j.id = ms.job_id AND j.status = 'purging';

GRANT SELECT ON tenancy.deletion_monitor_businesses, tenancy.deletion_monitor_stages TO menux_monitor;
