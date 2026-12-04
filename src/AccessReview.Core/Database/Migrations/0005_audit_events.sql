-- The audit log (decision 9). Each event's hash covers the previous event's hash, so editing,
-- deleting or reordering a row breaks the chain at that row. The app role can only add and read.
CREATE TABLE audit_events (
    seq           bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    id            uuid        NOT NULL UNIQUE,
    at            timestamptz NOT NULL,
    -- NULL for the system itself: the worker, or bootstrap-admin before any user exists.
    actor_user_id uuid        REFERENCES users (id),
    action        text        NOT NULL CHECK (action ~ '^[a-z][a-z0-9_.]{0,99}$'),
    target_type   text        NOT NULL CHECK (target_type ~ '^[a-z][a-z_]{0,49}$'),
    target_id     uuid,
    data          jsonb       NOT NULL CHECK (jsonb_typeof(data) = 'object'),
    prev_hash     bytea       NOT NULL CHECK (octet_length(prev_hash) = 32),
    hash          bytea       NOT NULL UNIQUE CHECK (octet_length(hash) = 32)
);
CREATE INDEX audit_events_target ON audit_events (target_type, target_id);

GRANT SELECT, INSERT ON audit_events TO access_review_app;
