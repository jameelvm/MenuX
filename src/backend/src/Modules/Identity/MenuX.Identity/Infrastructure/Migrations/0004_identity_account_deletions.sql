-- Slice 8b (TI-12): login accounts to delete at the identity provider. Written in the transaction that deletes the user
-- row, removed once the provider confirms, so a crash in between can't leave an account behind. Runs as menux_owner.
CREATE TABLE identity.account_deletions (
    tenant_id   uuid        NOT NULL,
    idp_issuer  text        NOT NULL,
    idp_subject text        NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, idp_issuer, idp_subject)
);
GRANT SELECT, INSERT, DELETE ON identity.account_deletions TO menux_platform;

-- Forced RLS without policies: only the platform role (BYPASSRLS) sees these rows.
ALTER TABLE identity.account_deletions ENABLE ROW LEVEL SECURITY;
ALTER TABLE identity.account_deletions FORCE ROW LEVEL SECURITY;
