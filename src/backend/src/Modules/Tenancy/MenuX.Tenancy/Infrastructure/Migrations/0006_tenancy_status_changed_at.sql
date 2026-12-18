-- Tenancy: when the status last changed, for the suspension-takedown reconciler (D5-13, D5-17, D5-18; doc 04
-- §4.1 "Suspension takedown" step 5; slice 5c). Runs as menux_owner.
--
-- The reconciler looks at every tenant that is not active or whose status changed in the last 7 days. The
-- column is owned by the existing BEFORE trigger, like status_version: set on INSERT and on a status change,
-- kept on any other update, so callers can't set or reset it.

ALTER TABLE tenancy.tenants ADD COLUMN status_changed_at timestamptz NOT NULL DEFAULT now();

CREATE INDEX tenants_status_changed_at ON tenancy.tenants (status_changed_at);

CREATE OR REPLACE FUNCTION tenancy.tenants_status_version()
    RETURNS trigger
    LANGUAGE plpgsql
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        NEW.status_version := 1;
        NEW.status_changed_at := now();
    ELSIF NEW.status IS DISTINCT FROM OLD.status THEN
        NEW.status_version := OLD.status_version + 1;
        NEW.status_changed_at := now();
    ELSE
        NEW.status_version := OLD.status_version;
        NEW.status_changed_at := OLD.status_changed_at;
    END IF;
    RETURN NEW;
END;
$$;
