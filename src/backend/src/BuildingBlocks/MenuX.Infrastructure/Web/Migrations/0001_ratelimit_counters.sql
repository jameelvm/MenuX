-- Shared admin API rate-limit counters (slice 6e, D6-21; doc 09 §4.6). Runs as menux_owner.
-- One row per bucket and fixed window: "user:{userId}" and "business:{tenantId}" per minute, "qr-create:{tenantId}"
-- per hour. Identifiers and counts only, no tenant content, so no Row-Level Security: the API increments any bucket
-- of the request it serves. Every API instance shares these rows, so the limits hold across instances.
-- The application may only increment; expired rows are deleted by the worker's cleanup sweep (platform role).

CREATE SCHEMA IF NOT EXISTS ratelimit;
GRANT USAGE ON SCHEMA ratelimit TO menux_app, menux_platform;

CREATE TABLE ratelimit.counters (
    bucket       text        NOT NULL CHECK (char_length(bucket) BETWEEN 1 AND 200),
    window_start timestamptz NOT NULL,
    hits         integer     NOT NULL CHECK (hits > 0),
    expires_at   timestamptz NOT NULL,
    PRIMARY KEY (bucket, window_start)
);

CREATE INDEX counters_expires_at ON ratelimit.counters (expires_at);

GRANT SELECT, INSERT, UPDATE ON ratelimit.counters TO menux_app;
GRANT SELECT, DELETE ON ratelimit.counters TO menux_platform;
