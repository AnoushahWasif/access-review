-- One row per email a reviewer gets about a campaign (#6). The unique key is what makes each one go out
-- once, however often the worker looks. The address isn't stored: it's read from users when sending.
CREATE TABLE reminders (
    id          uuid        PRIMARY KEY,
    campaign_id uuid        NOT NULL REFERENCES campaigns (id),
    user_id     uuid        NOT NULL REFERENCES users (id),
    kind        text        NOT NULL CHECK (kind IN ('started', 'due_soon', 'overdue')),
    created_at  timestamptz NOT NULL,
    job_id      uuid        REFERENCES jobs (id),
    sent_at     timestamptz,
    UNIQUE (campaign_id, user_id, kind)
);
CREATE INDEX reminders_unsent ON reminders (job_id) WHERE sent_at IS NULL;

-- DELETE: a reminder that's no longer needed when its turn comes is removed, so it can be planned again.
GRANT SELECT, INSERT, UPDATE, DELETE ON reminders TO access_review_app;
