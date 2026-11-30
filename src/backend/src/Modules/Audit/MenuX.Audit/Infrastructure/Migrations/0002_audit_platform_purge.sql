-- Audit: platform access for the tenant purge (week-2 deletion skeleton). A deleted tenant's audit events
-- are deleted with the tenant; the minimal deletion record stays in tenancy.tenant_deletion_jobs
-- (doc 08 §6). Privileges on the partitioned parent cover rows in every partition reached through it.

GRANT USAGE ON SCHEMA audit TO menux_platform;
GRANT SELECT, DELETE ON audit.audit_events TO menux_platform;
