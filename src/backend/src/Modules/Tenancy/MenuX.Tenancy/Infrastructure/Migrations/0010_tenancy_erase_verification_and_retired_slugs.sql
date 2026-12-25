-- Slice 8b: verification passes, retries and what stays after a deletion (doc 07 §7.3, doc 08 §4.1). Runs as menux_owner.

-- verify_stage: 0 = the first erase isn't finished, 1 = waiting for the 30-minute check, 2 = waiting for the 24-hour check.
-- failures: consecutive failures (attempts counts every claim); reset by a pass that succeeds.
ALTER TABLE tenancy.tenant_deletion_module_status
    ADD COLUMN verify_stage smallint NOT NULL DEFAULT 0 CHECK (verify_stage BETWEEN 0 AND 2),
    ADD COLUMN failures     integer  NOT NULL DEFAULT 0;

-- The web addresses (slugs) of deleted businesses are never given to another business: old links and printed codes
-- must not open someone else's menu. Only the SHA-256 is kept, with no link to the business (like publishing.qr_code_hashes).
CREATE TABLE tenancy.retired_slugs (
    slug_hash  bytea       PRIMARY KEY CHECK (octet_length(slug_hash) = 32),
    retired_at timestamptz NOT NULL DEFAULT now()
);
GRANT INSERT ON tenancy.retired_slugs TO menux_platform;

-- Forced RLS applies to the owner too, so the trigger function below (it runs as the owner) needs a policy to read.
ALTER TABLE tenancy.retired_slugs ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenancy.retired_slugs FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_reads ON tenancy.retired_slugs FOR SELECT TO menux_owner USING (true);

CREATE FUNCTION tenancy.slug_hash(p_slug text) RETURNS bytea
    LANGUAGE sql IMMUTABLE
    SET search_path = pg_catalog
AS $$ SELECT sha256(convert_to(lower(p_slug), 'UTF8')); $$;

-- SECURITY DEFINER: the application role can't read the table. AFTER INSERT, so that an insert which waited for the
-- finalizing transaction on the unique slug index sees the retired address. Same error as a slug that is in use.
CREATE FUNCTION tenancy.tenants_refuse_retired_slug() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM tenancy.retired_slugs WHERE slug_hash = tenancy.slug_hash(NEW.slug::text)) THEN
        RAISE EXCEPTION 'slug is not available' USING ERRCODE = 'unique_violation';
    END IF;
    RETURN NULL;
END;
$$;
CREATE TRIGGER tenants_refuse_retired_slug
    AFTER INSERT ON tenancy.tenants
    FOR EACH ROW EXECUTE FUNCTION tenancy.tenants_refuse_retired_slug();
