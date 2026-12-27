-- Slice 8e-2 (D8-7): the operator command records changes of the Super Admin list as platform events (tenant_id NULL).
-- Forced RLS also applies to the schema owner, so it writes through this function. Runs as menux_owner.
GRANT USAGE ON SCHEMA audit TO menux_rls_definer;
GRANT INSERT ON audit.audit_events TO menux_rls_definer;
GRANT CREATE ON SCHEMA audit TO menux_rls_definer;

CREATE FUNCTION audit.record_operator_event(p_action text, p_target_type text, p_target_id text)
    RETURNS void
    LANGUAGE sql SECURITY DEFINER
    SET search_path = pg_catalog, audit
AS $$
    INSERT INTO audit.audit_events (id, tenant_id, actor_type, action, target_type, target_id)
    VALUES (uuidv7(), NULL, 'system', p_action, p_target_type, p_target_id);
$$;
ALTER FUNCTION audit.record_operator_event(text, text, text) OWNER TO menux_rls_definer;
REVOKE CREATE ON SCHEMA audit FROM menux_rls_definer;
REVOKE ALL ON FUNCTION audit.record_operator_event(text, text, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION audit.record_operator_event(text, text, text) TO menux_owner;
