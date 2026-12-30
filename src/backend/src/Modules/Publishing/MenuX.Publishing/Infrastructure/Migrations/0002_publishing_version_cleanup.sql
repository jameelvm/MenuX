-- Slice 8e-7 (D5-5, D8-10): the Super Admin's settings for the cleanup of old menu versions. Runs as menux_owner.
-- One row for the whole platform and no business data, so there is no tenant_id and no row-level security. The
-- application login has no access to the tables: it uses the two functions, which check the Super Admin list again.
CREATE TABLE publishing.version_cleanup_settings (
    only_row    boolean     PRIMARY KEY DEFAULT true CHECK (only_row),
    enabled     boolean     NOT NULL DEFAULT true,
    age_months  integer     NOT NULL DEFAULT 12 CHECK (age_months BETWEEN 3 AND 60),
    row_version bigint      NOT NULL DEFAULT 1,
    last_run_at timestamptz NULL   -- the worker's last daily pass; the counts below are from then
);
INSERT INTO publishing.version_cleanup_settings DEFAULT VALUES;

-- What each possible age would clean up now, counted by the worker. Only totals: no business can be recognised.
CREATE TABLE publishing.version_cleanup_counts (
    age_months integer PRIMARY KEY CHECK (age_months BETWEEN 3 AND 60),
    versions   integer NOT NULL CHECK (versions >= 0),
    businesses integer NOT NULL CHECK (businesses >= 0)
);

GRANT USAGE ON SCHEMA publishing TO menux_platform, menux_rls_definer;
GRANT SELECT, UPDATE (last_run_at) ON publishing.version_cleanup_settings TO menux_platform;
GRANT SELECT, INSERT, DELETE ON publishing.version_cleanup_counts TO menux_platform;
GRANT SELECT, UPDATE (enabled, age_months, row_version) ON publishing.version_cleanup_settings TO menux_rls_definer;
GRANT SELECT ON publishing.version_cleanup_counts TO menux_rls_definer;
GRANT CREATE ON SCHEMA publishing TO menux_rls_definer;

-- plpgsql: looks up the identity function when it runs, whatever the order of the schemas.
CREATE FUNCTION publishing.super_admin_version_cleanup()
    RETURNS TABLE (enabled boolean, age_months integer, row_version bigint, last_run_at timestamptz, count_ages integer[], count_versions integer[], count_businesses integer[])
    LANGUAGE plpgsql STABLE SECURITY DEFINER
    SET search_path = pg_catalog, publishing
AS $$
BEGIN
    IF NOT identity.is_platform_admin() THEN
        RAISE EXCEPTION 'only for Super Admins' USING ERRCODE = 'insufficient_privilege';
    END IF;

    RETURN QUERY
        SELECT s.enabled, s.age_months, s.row_version, s.last_run_at,
            ARRAY(SELECT c.age_months FROM publishing.version_cleanup_counts c ORDER BY c.age_months),
            ARRAY(SELECT c.versions FROM publishing.version_cleanup_counts c ORDER BY c.age_months),
            ARRAY(SELECT c.businesses FROM publishing.version_cleanup_counts c ORDER BY c.age_months)
        FROM publishing.version_cleanup_settings s;
END
$$;
ALTER FUNCTION publishing.super_admin_version_cleanup() OWNER TO menux_rls_definer;
REVOKE ALL ON FUNCTION publishing.super_admin_version_cleanup() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION publishing.super_admin_version_cleanup() TO menux_app;

-- False if someone else saved since p_row_version was read.
CREATE FUNCTION publishing.super_admin_set_version_cleanup(p_enabled boolean, p_age_months integer, p_row_version bigint)
    RETURNS boolean
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, publishing
AS $$
BEGIN
    IF NOT identity.is_platform_admin() THEN
        RAISE EXCEPTION 'only for Super Admins' USING ERRCODE = 'insufficient_privilege';
    END IF;

    UPDATE publishing.version_cleanup_settings s
    SET enabled = p_enabled, age_months = p_age_months, row_version = s.row_version + 1
    WHERE s.row_version = p_row_version;
    RETURN FOUND;
END
$$;
ALTER FUNCTION publishing.super_admin_set_version_cleanup(boolean, integer, bigint) OWNER TO menux_rls_definer;
REVOKE ALL ON FUNCTION publishing.super_admin_set_version_cleanup(boolean, integer, bigint) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION publishing.super_admin_set_version_cleanup(boolean, integer, bigint) TO menux_app;
REVOKE CREATE ON SCHEMA publishing FROM menux_rls_definer;
