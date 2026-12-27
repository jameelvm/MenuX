-- Slice 8e-3 (D8-9): the names behind the user IDs in the Super Admins' own audit events. Only for Super Admins.
-- Runs as menux_owner.
GRANT CREATE ON SCHEMA identity TO menux_rls_definer;
CREATE FUNCTION identity.super_admin_people(p_ids uuid[])
    RETURNS TABLE (id uuid, display_name text)
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path = pg_catalog, identity
AS $$
    SELECT u.id, coalesce(nullif(u.display_name, ''), u.email::text) FROM identity.users u
    WHERE u.id = ANY (p_ids) AND identity.is_platform_admin();
$$;
ALTER FUNCTION identity.super_admin_people(uuid[]) OWNER TO menux_rls_definer;
REVOKE CREATE ON SCHEMA identity FROM menux_rls_definer;
REVOKE ALL ON FUNCTION identity.super_admin_people(uuid[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION identity.super_admin_people(uuid[]) TO menux_app;
