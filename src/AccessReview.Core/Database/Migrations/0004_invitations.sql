-- Invitations and the bootstrap setup link (S1, S2). The token itself is never stored, only
-- its SHA-256 (SR4); accepting claims the row with one conditional UPDATE, so a token works once.
CREATE TABLE invitations (
    id               uuid        PRIMARY KEY,
    email            text        NOT NULL CHECK (char_length(email) BETWEEN 3 AND 320),
    normalized_email text        NOT NULL,
    role             text        NOT NULL CHECK (role IN ('admin', 'auditor', 'member')),
    token_hash       bytea       NOT NULL UNIQUE CHECK (octet_length(token_hash) = 32),
    expires_at       timestamptz NOT NULL,
    used_at          timestamptz,
    -- NULL only for the setup link printed by bootstrap-admin.
    created_by       uuid        REFERENCES users (id),
    created_at       timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX invitations_unused ON invitations (expires_at) WHERE used_at IS NULL;

GRANT SELECT, INSERT, UPDATE ON invitations TO access_review_app;
