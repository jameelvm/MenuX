-- Tenancy: names, tax setting and price note in the public manifest (slice 7a; D7-9, D7-14, doc 04 §4.1). Runs as
-- menux_owner.
--
-- The public manifest now shows the business's name and the location's name, tax setting and price note, so the two
-- events of 0007 are also written when one of these changes. Same functions, owner and rights; consumers re-read.
-- price_display (0001) keeps its default '{}': no tax setting chosen, no note (D7-9: nothing is assumed).

CREATE OR REPLACE FUNCTION tenancy.locations_changed_outbox()
    RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF NEW.status IS DISTINCT FROM OLD.status
       OR NEW.timezone IS DISTINCT FROM OLD.timezone
       OR NEW.name IS DISTINCT FROM OLD.name
       OR NEW.price_display IS DISTINCT FROM OLD.price_display THEN
        INSERT INTO tenancy.outbox (id, queue, type, tenant_id, payload)
        VALUES (uuidv7(), 'events', 'tenancy.location_changed', NEW.tenant_id,
                jsonb_build_object('tenantId', NEW.tenant_id, 'locationId', NEW.id));
    END IF;
    RETURN NULL;
END;
$$;

DROP TRIGGER locations_changed_outbox ON tenancy.locations;
CREATE TRIGGER locations_changed_outbox
    AFTER UPDATE OF status, timezone, name, price_display ON tenancy.locations
    FOR EACH ROW EXECUTE FUNCTION tenancy.locations_changed_outbox();

CREATE OR REPLACE FUNCTION tenancy.tenants_profile_changed_outbox()
    RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF NEW.market_pack IS DISTINCT FROM OLD.market_pack
       OR NEW.default_language IS DISTINCT FROM OLD.default_language
       OR NEW.supported_languages IS DISTINCT FROM OLD.supported_languages
       OR NEW.display_name IS DISTINCT FROM OLD.display_name THEN
        INSERT INTO tenancy.outbox (id, queue, type, tenant_id, payload)
        VALUES (uuidv7(), 'events', 'tenancy.tenant_profile_changed', NEW.id, jsonb_build_object('tenantId', NEW.id));
    END IF;
    RETURN NULL;
END;
$$;

DROP TRIGGER tenants_profile_changed_outbox ON tenancy.tenants;
CREATE TRIGGER tenants_profile_changed_outbox
    AFTER UPDATE OF market_pack, default_language, supported_languages, display_name ON tenancy.tenants
    FOR EACH ROW EXECUTE FUNCTION tenancy.tenants_profile_changed_outbox();
