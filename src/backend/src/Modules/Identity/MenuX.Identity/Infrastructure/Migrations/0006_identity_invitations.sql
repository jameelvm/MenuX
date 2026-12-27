-- Slice 8e-1 (D8-8): staff invitations by email, and the Identity outbox for the email tasks. Runs as menux_owner.

CREATE TABLE identity.invitations (
    tenant_id    uuid        NOT NULL,
    id           uuid        NOT NULL,
    email        citext      NOT NULL,
    role_id      uuid        NOT NULL REFERENCES identity.roles (id),
    location_ids uuid[]      NOT NULL DEFAULT '{}',   -- empty = all locations, as membership_locations
    status       text        NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'accepted', 'cancelled')),
    token_hash   bytea       NULL,                    -- SHA-256 of the link's code; NULL until the email task made one
    send_number  integer     NOT NULL DEFAULT 1,      -- grows with every "Send again"; an older email task does nothing
    requested_at timestamptz NOT NULL DEFAULT now(),  -- when the newest email was asked for
    sent_at      timestamptz NULL,                    -- when the mail server accepted it
    expires_at   timestamptz NOT NULL,
    invited_by   uuid        NOT NULL,                -- user who invited or last sent again; their rights are checked on accepting
    accepted_by  uuid        NULL,
    accepted_at  timestamptz NULL,
    created_at   timestamptz NOT NULL DEFAULT now(),
    updated_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, id),
    CHECK ((status = 'accepted') = (accepted_by IS NOT NULL AND accepted_at IS NOT NULL))
);
-- One waiting invitation per person and business.
CREATE UNIQUE INDEX invitations_waiting ON identity.invitations (tenant_id, email) WHERE status = 'pending';
CREATE UNIQUE INDEX invitations_token ON identity.invitations (token_hash) WHERE token_hash IS NOT NULL;
CREATE INDEX invitations_created ON identity.invitations (tenant_id, created_at);

-- The app role can store a hash but never read one: a link is only ever found through find_invitation.
GRANT INSERT (tenant_id, id, email, role_id, location_ids, expires_at, invited_by) ON identity.invitations TO menux_app;
GRANT SELECT (tenant_id, id, email, role_id, location_ids, status, send_number, requested_at, sent_at, expires_at,
    invited_by, accepted_by, accepted_at, created_at, updated_at) ON identity.invitations TO menux_app;
GRANT UPDATE (status, token_hash, send_number, requested_at, sent_at, expires_at, invited_by, accepted_by, accepted_at,
    updated_at) ON identity.invitations TO menux_app;
GRANT SELECT, DELETE ON identity.invitations TO menux_platform;

ALTER TABLE identity.invitations ENABLE ROW LEVEL SECURITY;
ALTER TABLE identity.invitations FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON identity.invitations
    USING (tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid);

-- The invited person isn't a member yet, so no tenant is set: whoever has the link's code finds its invitation, and only
-- the two IDs. SECURITY DEFINER, owned by menux_rls_definer, as find_user_id (0001).
CREATE FUNCTION identity.find_invitation(p_token_hash bytea)
    RETURNS TABLE (tenant_id uuid, invitation_id uuid)
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path = pg_catalog, identity
AS $$
    SELECT i.tenant_id, i.id FROM identity.invitations i WHERE i.token_hash = p_token_hash;
$$;
GRANT SELECT (tenant_id, id, token_hash) ON identity.invitations TO menux_rls_definer;
GRANT CREATE ON SCHEMA identity TO menux_rls_definer;
ALTER FUNCTION identity.find_invitation(bytea) OWNER TO menux_rls_definer;
REVOKE CREATE ON SCHEMA identity FROM menux_rls_definer;
REVOKE ALL ON FUNCTION identity.find_invitation(bytea) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION identity.find_invitation(bytea) TO menux_app;

-- Outbox (ADR-18), as tenancy.outbox: identifiers only, never an email address or a link.
CREATE TABLE identity.outbox (
    id           uuid        PRIMARY KEY,
    queue        text        NOT NULL CHECK (queue = 'notifications'),
    type         text        NOT NULL,
    tenant_id    uuid        NOT NULL,
    payload      jsonb       NOT NULL,
    occurred_at  timestamptz NOT NULL DEFAULT now(),
    published_at timestamptz NULL,
    attempts     integer     NOT NULL DEFAULT 0,
    trace_parent text        NULL,
    trace_state  text        NULL
);
CREATE INDEX outbox_unsent ON identity.outbox (occurred_at, id) WHERE published_at IS NULL;
GRANT INSERT ON identity.outbox TO menux_app;
GRANT SELECT, UPDATE, DELETE ON identity.outbox TO menux_platform;
ALTER TABLE identity.outbox ENABLE ROW LEVEL SECURITY;
ALTER TABLE identity.outbox FORCE ROW LEVEL SECURITY;
CREATE POLICY app_insert ON identity.outbox FOR INSERT TO menux_app
    WITH CHECK (tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid);
