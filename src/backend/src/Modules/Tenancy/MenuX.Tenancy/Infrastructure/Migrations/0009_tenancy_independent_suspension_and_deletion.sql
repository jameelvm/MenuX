-- Tenancy: suspension and deletion are independent (D8-4, product owner 2026-12-25; doc 08 §4.1). Runs as menux_owner.
--
-- Two facts are stored: suspended_at (a suspension applies) and deletion_requested_at (the owner asked for
-- deletion). tenancy.tenants.status stays the one authoritative value every reader uses (D5-7) and is derived from
-- them by the existing BEFORE trigger, for the statuses active, suspended and pending_deletion:
--   deletion requested → pending_deletion; otherwise suspended → suspended; otherwise active.
-- So cancelling a deletion returns a suspended business to 'suspended', never to 'active'.
--
-- Code and manual SQL may still name a status directly; the trigger turns it into the facts first:
--   'suspended'         sets the suspension (a requested deletion stays requested)
--   'pending_deletion'  requests deletion (a suspension stays)
--   'active'            from pending_deletion: cancels the deletion; otherwise lifts the suspension
-- Once erasing has started ('deleting'), only 'deleted' can follow.

ALTER TABLE tenancy.tenants ADD COLUMN suspended_at timestamptz NULL;

-- Existing rows, before the new trigger applies. Forced RLS also applies to the owner, so it is lifted for this update.
ALTER TABLE tenancy.tenants NO FORCE ROW LEVEL SECURITY;
UPDATE tenancy.tenants SET suspended_at = status_changed_at WHERE status = 'suspended';
UPDATE tenancy.tenants SET deletion_requested_at = status_changed_at WHERE status = 'pending_deletion' AND deletion_requested_at IS NULL;
UPDATE tenancy.tenants SET deletion_requested_at = NULL WHERE status IN ('pending', 'active', 'suspended') AND deletion_requested_at IS NOT NULL;
ALTER TABLE tenancy.tenants FORCE ROW LEVEL SECURITY;

CREATE OR REPLACE FUNCTION tenancy.tenants_status_version()
    RETURNS trigger
    LANGUAGE plpgsql
    SET search_path = pg_catalog, tenancy
AS $$
BEGIN
    IF TG_OP = 'UPDATE' AND OLD.status IN ('deleting', 'deleted') AND NEW.status IS DISTINCT FROM OLD.status
       AND NEW.status <> 'deleted' THEN
        RAISE EXCEPTION 'tenant % is %: its status can no longer change to %', OLD.id, OLD.status, NEW.status
            USING ERRCODE = 'check_violation';
    END IF;

    IF NEW.status IN ('active', 'suspended', 'pending_deletion') THEN
        IF TG_OP = 'INSERT' OR NEW.status IS DISTINCT FROM OLD.status THEN
            IF NEW.status = 'suspended' THEN
                NEW.suspended_at := coalesce(NEW.suspended_at, now());
            ELSIF NEW.status = 'pending_deletion' THEN
                NEW.deletion_requested_at := coalesce(NEW.deletion_requested_at, now());
            ELSE
                NEW.deletion_requested_at := NULL;
                IF TG_OP = 'INSERT' OR OLD.status <> 'pending_deletion' THEN
                    NEW.suspended_at := NULL;
                END IF;
            END IF;
        END IF;

        NEW.status := CASE
            WHEN NEW.deletion_requested_at IS NOT NULL THEN 'pending_deletion'
            WHEN NEW.suspended_at IS NOT NULL THEN 'suspended'
            ELSE 'active' END;
        IF NEW.suspended_at IS NULL THEN
            NEW.suspended_reason := NULL;
        END IF;
    END IF;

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

-- "UPDATE OF status" fires only when the statement itself names status. The status can now change through
-- suspended_at or deletion_requested_at alone, so the event trigger must look at every update (its function
-- compares old and new status).
DROP TRIGGER tenants_status_changed_outbox ON tenancy.tenants;
CREATE TRIGGER tenants_status_changed_outbox
    AFTER INSERT OR UPDATE ON tenancy.tenants
    FOR EACH ROW EXECUTE FUNCTION tenancy.tenants_status_changed_outbox();
