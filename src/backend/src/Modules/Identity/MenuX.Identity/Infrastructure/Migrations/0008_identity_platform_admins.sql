-- Slice 8e-2 (D8-7): the Super Admins ("platform admins", doc 03 §1). Runs as menux_owner.
-- Only the operator command (MenuX.Host.Migrator, owner role) changes the list; no screen and no API does. Forced RLS
-- without policies: the application can't read or write it, it can only ask about the signed-in person.
-- The foreign key has no cascade: a Super Admin's user row can't be deleted by mistake, whatever deletes it.
CREATE TABLE identity.platform_admins (
    user_id  uuid        PRIMARY KEY REFERENCES identity.users (id),
    added_at timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE identity.platform_admins ENABLE ROW LEVEL SECURITY;
ALTER TABLE identity.platform_admins FORCE ROW LEVEL SECURITY;

-- The erase of a business skips these people (BYPASSRLS role; read only).
GRANT SELECT ON identity.platform_admins TO menux_platform;

GRANT SELECT, INSERT, DELETE ON identity.platform_admins TO menux_rls_definer;
GRANT CREATE ON SCHEMA identity TO menux_rls_definer;

-- No argument: it only ever answers for the user of the session, and only while the account is active.
CREATE FUNCTION identity.is_platform_admin()
    RETURNS boolean
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path = pg_catalog, identity
AS $$
    SELECT EXISTS (
        SELECT 1 FROM identity.platform_admins a JOIN identity.users u ON u.id = a.user_id
        WHERE a.user_id = nullif(current_setting('app.user_id', true), '')::uuid AND u.status = 'active');
$$;
ALTER FUNCTION identity.is_platform_admin() OWNER TO menux_rls_definer;
REVOKE ALL ON FUNCTION identity.is_platform_admin() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION identity.is_platform_admin() TO menux_app;

-- Operator command only. No row = no active account with this email; changed = false: it already was (not) on the list.
-- lower(): the citext operators aren't on the pinned search_path.
CREATE FUNCTION identity.set_platform_admin(p_email text, p_admin boolean)
    RETURNS TABLE (user_id uuid, changed boolean)
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, identity
AS $$
DECLARE
    v_user uuid;
BEGIN
    -- Someone disabled can still be removed, never added.
    SELECT u.id INTO v_user FROM identity.users u
    WHERE lower(u.email::text) = lower(p_email) AND (u.status = 'active' OR NOT p_admin);
    IF v_user IS NULL THEN
        RETURN;
    END IF;

    IF p_admin THEN
        INSERT INTO identity.platform_admins AS a (user_id) VALUES (v_user) ON CONFLICT ON CONSTRAINT platform_admins_pkey DO NOTHING;
    ELSE
        DELETE FROM identity.platform_admins a WHERE a.user_id = v_user;
    END IF;
    RETURN QUERY SELECT v_user, FOUND;
END
$$;
ALTER FUNCTION identity.set_platform_admin(text, boolean) OWNER TO menux_rls_definer;
REVOKE ALL ON FUNCTION identity.set_platform_admin(text, boolean) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION identity.set_platform_admin(text, boolean) TO menux_owner;

CREATE FUNCTION identity.list_platform_admins()
    RETURNS TABLE (email text, added_at timestamptz)
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path = pg_catalog, identity
AS $$
    SELECT u.email::text, a.added_at FROM identity.platform_admins a JOIN identity.users u ON u.id = a.user_id ORDER BY a.added_at;
$$;
ALTER FUNCTION identity.list_platform_admins() OWNER TO menux_rls_definer;
REVOKE ALL ON FUNCTION identity.list_platform_admins() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION identity.list_platform_admins() TO menux_owner;

REVOKE CREATE ON SCHEMA identity FROM menux_rls_definer;
