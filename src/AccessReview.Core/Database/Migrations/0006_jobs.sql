-- The job queue (decision 6). A job is inserted in the same transaction as the change that needs
-- it; workers claim with FOR UPDATE SKIP LOCKED and hold a lease while they run it.
CREATE TABLE jobs (
    id           uuid        PRIMARY KEY,
    kind         text        NOT NULL CHECK (kind ~ '^[a-z][a-z_.]{0,49}$'),
    payload      jsonb       NOT NULL CHECK (jsonb_typeof(payload) = 'object'),
    status       text        NOT NULL DEFAULT 'queued'
                             CHECK (status IN ('queued', 'running', 'succeeded', 'failed')),
    attempts     integer     NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 5),
    run_after    timestamptz NOT NULL,
    locked_until timestamptz,
    locked_by    text        CHECK (char_length(locked_by) <= 200),
    last_error   text        CHECK (char_length(last_error) <= 2000),
    created_at   timestamptz NOT NULL DEFAULT now(),
    finished_at  timestamptz,
    -- A lease exactly while running, so a crashed worker's job can always be found again.
    CHECK ((status = 'running') = (locked_until IS NOT NULL AND locked_by IS NOT NULL)),
    CHECK ((status IN ('succeeded', 'failed')) = (finished_at IS NOT NULL))
);
-- Only jobs a worker could still pick up; finished ones drop out of the index.
CREATE INDEX jobs_runnable ON jobs (run_after) WHERE status IN ('queued', 'running');

GRANT SELECT, INSERT, UPDATE ON jobs TO access_review_app;
