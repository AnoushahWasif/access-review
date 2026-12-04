-- Uploaded CSV files waiting for, or done with, their import job (threat D1: imports run in the
-- worker, not the request). The file stays as uploaded, with its hash, as evidence of what was imported.
CREATE TABLE uploads (
    id          uuid        PRIMARY KEY,
    kind        text        NOT NULL CHECK (kind IN ('people', 'system')),
    system_id   uuid        REFERENCES systems (id),
    file_name   text        NOT NULL CHECK (char_length(file_name) BETWEEN 1 AND 256),
    sha256      bytea       NOT NULL CHECK (octet_length(sha256) = 32),
    content     bytea       NOT NULL CHECK (octet_length(content) BETWEEN 1 AND 5242880),
    confirm     boolean     NOT NULL DEFAULT false,
    uploaded_by uuid        NOT NULL REFERENCES users (id),
    uploaded_at timestamptz NOT NULL DEFAULT now(),
    job_id      uuid        NOT NULL UNIQUE REFERENCES jobs (id),
    -- Set by the import job, in the same transaction as the import itself.
    outcome     jsonb,
    CHECK ((kind = 'system') = (system_id IS NOT NULL))
);

GRANT SELECT, INSERT, UPDATE ON uploads TO access_review_app;
