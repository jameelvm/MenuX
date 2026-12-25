-- Slice 8b: platform audit events (tenant_id NULL), such as "business deleted" (doc 07 §7.3 step 5). They belong to no
-- tenant, so the tenant's own audit purge doesn't remove them. Runs as menux_owner.
GRANT INSERT ON audit.audit_events TO menux_platform;
