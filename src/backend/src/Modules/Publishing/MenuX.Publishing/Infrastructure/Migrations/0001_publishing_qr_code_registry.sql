-- Publishing: permanent registry of QR codes ever issued (slice 6e, D6-22, product owner 2026-12-21). Runs as menux_owner.
-- A code is reserved here before it is used, as the SHA-256 of the code (never the code itself) with no link to the
-- business. Rows are never updated or deleted: they survive revocation and the business's deletion, so no code is
-- ever issued twice. The application may only insert (INSERT ... ON CONFLICT DO NOTHING needs no SELECT); no other
-- role, including the purge's platform role, has any access.

CREATE SCHEMA IF NOT EXISTS publishing;
GRANT USAGE ON SCHEMA publishing TO menux_app;

CREATE TABLE publishing.qr_code_hashes (
    code_hash   bytea       PRIMARY KEY CHECK (octet_length(code_hash) = 32),
    reserved_at timestamptz NOT NULL DEFAULT now()
);

GRANT INSERT ON publishing.qr_code_hashes TO menux_app;
