-- D8-9 (2026-12-27): when a business is permanently deleted, the text of its suspension reasons is erased, because it can
-- contain personal details. Who, when, what and the business ID stay. Runs as menux_owner.
--
-- The worker's login still can't change audit events: this function removes that one value and nothing else.
GRANT UPDATE (metadata) ON audit.audit_events TO menux_rls_definer;
GRANT CREATE ON SCHEMA audit TO menux_rls_definer;

CREATE FUNCTION audit.erase_suspension_reasons(p_tenant uuid)
    RETURNS bigint
    LANGUAGE sql SECURITY DEFINER
    SET search_path = pg_catalog, audit
AS $$
    WITH erased AS (
        UPDATE audit.audit_events SET metadata = metadata - 'reason'
        WHERE tenant_id IS NULL AND actor_type = 'staff' AND action = 'tenant.suspended'
          AND target_type = 'tenant' AND target_id = p_tenant::text AND metadata ? 'reason'
        RETURNING 1)
    SELECT count(*) FROM erased;
$$;
ALTER FUNCTION audit.erase_suspension_reasons(uuid) OWNER TO menux_rls_definer;
REVOKE CREATE ON SCHEMA audit FROM menux_rls_definer;
REVOKE ALL ON FUNCTION audit.erase_suspension_reasons(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.erase_suspension_reasons(uuid) TO menux_platform;
