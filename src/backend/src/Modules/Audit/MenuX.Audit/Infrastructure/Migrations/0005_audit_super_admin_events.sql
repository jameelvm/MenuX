-- Slice 8e-3 (D8-9): what a Super Admin does, for example suspending a business and the internal reason. These are platform
-- events (tenant_id NULL): the application login can't read them, so they never appear in a business's own audit log or
-- export. Written and read only through these functions, which check the Super Admin list. Runs as menux_owner.
GRANT SELECT ON audit.audit_events TO menux_rls_definer;
GRANT CREATE ON SCHEMA audit TO menux_rls_definer;

-- The person comes from the session, never from the caller.
CREATE FUNCTION audit.record_super_admin_event(p_action text, p_target_type text, p_target_id text, p_correlation_id text, p_metadata jsonb)
    RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, audit
AS $$
BEGIN
    IF NOT identity.is_platform_admin() THEN
        RAISE EXCEPTION 'only for Super Admins' USING ERRCODE = 'insufficient_privilege';
    END IF;

    INSERT INTO audit.audit_events (id, tenant_id, actor_type, actor_id, action, target_type, target_id, correlation_id, metadata)
    VALUES (uuidv7(), NULL, 'staff', current_setting('app.user_id')::uuid, p_action, p_target_type, p_target_id, p_correlation_id, p_metadata);
END
$$;
ALTER FUNCTION audit.record_super_admin_event(text, text, text, text, jsonb) OWNER TO menux_rls_definer;
REVOKE ALL ON FUNCTION audit.record_super_admin_event(text, text, text, text, jsonb) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.record_super_admin_event(text, text, text, text, jsonb) TO menux_app;

-- Newest first, only what Super Admins did to this one target.
CREATE FUNCTION audit.super_admin_events(p_target_type text, p_target_id text, p_limit integer)
    RETURNS TABLE (occurred_at timestamptz, actor_id uuid, action text, metadata jsonb)
    LANGUAGE plpgsql STABLE SECURITY DEFINER
    SET search_path = pg_catalog, audit
AS $$
BEGIN
    IF NOT identity.is_platform_admin() THEN
        RAISE EXCEPTION 'only for Super Admins' USING ERRCODE = 'insufficient_privilege';
    END IF;

    RETURN QUERY
        SELECT e.occurred_at, e.actor_id, e.action, e.metadata FROM audit.audit_events e
        WHERE e.tenant_id IS NULL AND e.actor_type = 'staff' AND e.target_type = p_target_type AND e.target_id = p_target_id
        ORDER BY e.occurred_at DESC, e.id DESC
        LIMIT p_limit;
END
$$;
ALTER FUNCTION audit.super_admin_events(text, text, integer) OWNER TO menux_rls_definer;
REVOKE ALL ON FUNCTION audit.super_admin_events(text, text, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.super_admin_events(text, text, integer) TO menux_app;
REVOKE CREATE ON SCHEMA audit FROM menux_rls_definer;

CREATE INDEX audit_events_platform_target ON audit.audit_events (target_id, occurred_at DESC) WHERE tenant_id IS NULL;
