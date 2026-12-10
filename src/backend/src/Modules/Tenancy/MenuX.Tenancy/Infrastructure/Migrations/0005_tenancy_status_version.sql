-- Tenancy: tenant-status fencing (D5-7, product owner 2026-12-09; doc 08 §4.1, doc 04 §4.1). Runs as menux_owner.
--
-- tenancy.tenants.status stays authoritative. Every status change, from any code path (API, deletion
-- supervisor, manual SQL), increases status_version and writes a tenancy.tenant_status_changed outbox row
-- in the same transaction. Publishing projects it into TENANTGUARD and ignores older versions; the publish
-- commit reads status/status_version FOR SHARE (RunWhileTenantActiveAsync).

ALTER TABLE tenancy.tenants ADD COLUMN status_version bigint NOT NULL DEFAULT 0;

-- BEFORE: owns status_version. A new tenant starts at 1; a status change adds 1; any other update keeps the
-- old value, so callers can't set or reset it ([D] protects the monotonic version from direct writes).
CREATE FUNCTION tenancy.tenants_status_version()
    RETURNS trigger
    LANGUAGE plpgsql
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        NEW.status_version := 1;
    ELSIF NEW.status IS DISTINCT FROM OLD.status THEN
        NEW.status_version := OLD.status_version + 1;
    ELSE
        NEW.status_version := OLD.status_version;
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER tenants_status_version
    BEFORE INSERT OR UPDATE ON tenancy.tenants
    FOR EACH ROW EXECUTE FUNCTION tenancy.tenants_status_version();

-- AFTER: the outbox row, only when the row was really written (no row = no event). SECURITY DEFINER, owned
-- by menux_rls_definer (BYPASSRLS, INSERT on the outbox only), because the platform supervisor and tenant
-- creation may run without app.tenant_id matching the row; search_path pinned against hijacking.
-- Message: identifiers and the version only (ADR-18 §4); the consumer re-reads the status fresh.
CREATE FUNCTION tenancy.tenants_status_changed_outbox()
    RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF TG_OP = 'INSERT' OR NEW.status IS DISTINCT FROM OLD.status THEN
        INSERT INTO tenancy.outbox (id, queue, type, tenant_id, payload)
        VALUES (uuidv7(), 'events', 'tenancy.tenant_status_changed', NEW.id,
                jsonb_build_object('tenantId', NEW.id, 'status', NEW.status, 'statusVersion', NEW.status_version));
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER tenants_status_changed_outbox
    AFTER INSERT OR UPDATE OF status ON tenancy.tenants
    FOR EACH ROW EXECUTE FUNCTION tenancy.tenants_status_changed_outbox();

GRANT USAGE ON SCHEMA tenancy TO menux_rls_definer;
GRANT INSERT ON tenancy.outbox TO menux_rls_definer;
-- A new owner needs CREATE on the schema at the moment of the ownership change; revoked straight after.
GRANT CREATE ON SCHEMA tenancy TO menux_rls_definer;
ALTER FUNCTION tenancy.tenants_status_changed_outbox() OWNER TO menux_rls_definer;
REVOKE CREATE ON SCHEMA tenancy FROM menux_rls_definer;
REVOKE ALL ON FUNCTION tenancy.tenants_status_changed_outbox() FROM PUBLIC;
