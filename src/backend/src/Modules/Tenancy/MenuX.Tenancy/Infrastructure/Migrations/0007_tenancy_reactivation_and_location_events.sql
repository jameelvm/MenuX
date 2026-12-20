-- Tenancy: reactivation and public-input events (slice 6c; D6-12…D6-15, doc 04 §4.1). Runs as menux_owner.
--
-- 1. previous_status: the status before the last change, owned by the existing BEFORE trigger like
--    status_version, so callers can't set it. A reactivation is "active, previous status suspended or
--    pending_deletion"; consumers read it fresh with status_version (the event payload isn't trusted).
-- 2. tenancy.location_changed: written in the same transaction as every change of a location's status or time
--    zone, from any code path (D5-19 (5)). The location's public manifest shows both.
-- 3. tenancy.tenant_profile_changed: written with every change of the tenant's market pack, default language or
--    languages, which every public manifest of the tenant lists.
-- Messages carry identifiers only (ADR-18 §4); consumers re-read the current state.

ALTER TABLE tenancy.tenants ADD COLUMN previous_status text NULL;

CREATE OR REPLACE FUNCTION tenancy.tenants_status_version()
    RETURNS trigger
    LANGUAGE plpgsql
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        NEW.status_version := 1;
        NEW.status_changed_at := now();
        NEW.previous_status := NULL;
    ELSIF NEW.status IS DISTINCT FROM OLD.status THEN
        NEW.status_version := OLD.status_version + 1;
        NEW.status_changed_at := now();
        NEW.previous_status := OLD.status;
    ELSE
        NEW.status_version := OLD.status_version;
        NEW.status_changed_at := OLD.status_changed_at;
        NEW.previous_status := OLD.previous_status;
    END IF;
    RETURN NEW;
END;
$$;

-- AFTER triggers, SECURITY DEFINER owned by menux_rls_definer (INSERT on the outbox only), as the status event's
-- trigger (0005): manual or platform updates may run without a matching app.tenant_id. search_path pinned.
CREATE FUNCTION tenancy.locations_changed_outbox()
    RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF NEW.status IS DISTINCT FROM OLD.status OR NEW.timezone IS DISTINCT FROM OLD.timezone THEN
        INSERT INTO tenancy.outbox (id, queue, type, tenant_id, payload)
        VALUES (uuidv7(), 'events', 'tenancy.location_changed', NEW.tenant_id,
                jsonb_build_object('tenantId', NEW.tenant_id, 'locationId', NEW.id));
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER locations_changed_outbox
    AFTER UPDATE OF status, timezone ON tenancy.locations
    FOR EACH ROW EXECUTE FUNCTION tenancy.locations_changed_outbox();

CREATE FUNCTION tenancy.tenants_profile_changed_outbox()
    RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF NEW.market_pack IS DISTINCT FROM OLD.market_pack
       OR NEW.default_language IS DISTINCT FROM OLD.default_language
       OR NEW.supported_languages IS DISTINCT FROM OLD.supported_languages THEN
        INSERT INTO tenancy.outbox (id, queue, type, tenant_id, payload)
        VALUES (uuidv7(), 'events', 'tenancy.tenant_profile_changed', NEW.id, jsonb_build_object('tenantId', NEW.id));
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER tenants_profile_changed_outbox
    AFTER UPDATE OF market_pack, default_language, supported_languages ON tenancy.tenants
    FOR EACH ROW EXECUTE FUNCTION tenancy.tenants_profile_changed_outbox();

-- A new owner needs CREATE on the schema at the moment of the ownership change; revoked straight after.
GRANT CREATE ON SCHEMA tenancy TO menux_rls_definer;
ALTER FUNCTION tenancy.locations_changed_outbox() OWNER TO menux_rls_definer;
ALTER FUNCTION tenancy.tenants_profile_changed_outbox() OWNER TO menux_rls_definer;
REVOKE CREATE ON SCHEMA tenancy FROM menux_rls_definer;
REVOKE ALL ON FUNCTION tenancy.locations_changed_outbox() FROM PUBLIC;
REVOKE ALL ON FUNCTION tenancy.tenants_profile_changed_outbox() FROM PUBLIC;
