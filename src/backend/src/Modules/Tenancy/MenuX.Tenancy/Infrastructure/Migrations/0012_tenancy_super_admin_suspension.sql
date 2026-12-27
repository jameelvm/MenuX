-- Slice 8e-3 (D8-9): a Super Admin lists businesses, suspends and reactivates them. Runs as menux_owner.
--
-- The application login sees only the selected business (forced RLS) and must not use the worker's login (D8-7), so these
-- narrow functions are its only way. Each one checks the Super Admin list again: a missing check in the API opens nothing.
-- plpgsql: the identity schema is created after this one, and plpgsql looks the function up when it runs.
-- The reason is never stored here: owners can read their own row. It is in the platform audit events (audit/0005).
GRANT SELECT ON tenancy.tenants TO menux_rls_definer;
GRANT UPDATE (suspended_at, updated_at, row_version) ON tenancy.tenants TO menux_rls_definer;
GRANT CREATE ON SCHEMA tenancy TO menux_rls_definer;

-- p_tenant: one business. Otherwise all, by name, p_search = part of the name or web address. Erased ones have no name and aren't listed.
CREATE FUNCTION tenancy.super_admin_tenants(p_tenant uuid, p_search text, p_limit integer)
    RETURNS TABLE (id uuid, slug text, display_name text, status text, suspended_at timestamptz, deletion_requested_at timestamptz, created_at timestamptz)
    LANGUAGE plpgsql STABLE SECURITY DEFINER
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF NOT identity.is_platform_admin() THEN
        RAISE EXCEPTION 'only for Super Admins' USING ERRCODE = 'insufficient_privilege';
    END IF;

    RETURN QUERY
        SELECT t.id, t.slug::text, t.display_name, t.status, t.suspended_at, t.deletion_requested_at, t.created_at
        FROM tenancy.tenants t
        WHERE t.status <> 'deleted'
          AND (p_tenant IS NULL OR t.id = p_tenant)
          AND (p_search IS NULL OR strpos(lower(t.display_name), lower(p_search)) > 0 OR strpos(lower(t.slug::text), lower(p_search)) > 0)
        ORDER BY lower(t.display_name), t.id
        LIMIT p_limit;
END
$$;
ALTER FUNCTION tenancy.super_admin_tenants(uuid, text, integer) OWNER TO menux_rls_definer;
REVOKE ALL ON FUNCTION tenancy.super_admin_tenants(uuid, text, integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION tenancy.super_admin_tenants(uuid, text, integer) TO menux_app;

-- Changes only the suspension; the status, its version and the takedown event follow from the existing triggers (D8-4).
-- Answers 'changed', 'unchanged' (it already is, or isn't, suspended), 'not_possible' (not active yet, or being erased)
-- or 'not_found'. The row lock makes two Super Admins, a deletion request and the start of erasing wait for each other.
CREATE FUNCTION tenancy.super_admin_set_suspension(p_tenant uuid, p_suspended boolean)
    RETURNS text
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, tenancy
AS $$
DECLARE
    v_status text;
    v_suspended_at timestamptz;
BEGIN
    IF NOT identity.is_platform_admin() THEN
        RAISE EXCEPTION 'only for Super Admins' USING ERRCODE = 'insufficient_privilege';
    END IF;

    SELECT t.status, t.suspended_at INTO v_status, v_suspended_at FROM tenancy.tenants t WHERE t.id = p_tenant FOR UPDATE;
    IF NOT FOUND OR v_status = 'deleted' THEN
        RETURN 'not_found';
    ELSIF v_status NOT IN ('active', 'suspended', 'pending_deletion') THEN
        RETURN 'not_possible';
    ELSIF (v_suspended_at IS NOT NULL) = p_suspended THEN
        RETURN 'unchanged';
    END IF;

    UPDATE tenancy.tenants t
    SET suspended_at = CASE WHEN p_suspended THEN now() END, updated_at = now(), row_version = t.row_version + 1
    WHERE t.id = p_tenant;
    RETURN 'changed';
END
$$;
ALTER FUNCTION tenancy.super_admin_set_suspension(uuid, boolean) OWNER TO menux_rls_definer;
REVOKE ALL ON FUNCTION tenancy.super_admin_set_suspension(uuid, boolean) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION tenancy.super_admin_set_suspension(uuid, boolean) TO menux_app;

REVOKE CREATE ON SCHEMA tenancy FROM menux_rls_definer;
