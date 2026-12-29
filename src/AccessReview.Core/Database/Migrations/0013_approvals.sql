-- Sensitive Admin actions waiting for a second Admin (#3). The row holds what was asked for, and approving it
-- runs the action. An invited email is kept here, never in the audit log, as in invitations.
CREATE TABLE approvals (
    id           uuid        PRIMARY KEY,
    kind         text        NOT NULL CHECK (kind IN ('campaign_close', 'item_reassign', 'reviewer_reassign', 'user_invite', 'user_change')),
    campaign_id  uuid        REFERENCES campaigns (id),
    -- The campaign, item, reviewer or user it's about. Null for an invitation: nobody exists yet.
    target_id    uuid,
    details      jsonb       NOT NULL,
    reason       text        CHECK (length(reason) <= 2000),
    requested_by uuid        NOT NULL REFERENCES users (id),
    requested_at timestamptz NOT NULL,
    expires_at   timestamptz NOT NULL,
    status       text        NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'approved', 'rejected', 'withdrawn', 'expired')),
    decided_by   uuid        REFERENCES users (id),
    decided_at   timestamptz,
    CHECK ((status IN ('pending', 'expired')) = (decided_by IS NULL)),
    CHECK ((decided_by IS NULL) = (decided_at IS NULL)),
    -- The rule itself, whatever the code above does.
    CONSTRAINT approvals_second_person CHECK (status NOT IN ('approved', 'rejected') OR decided_by <> requested_by)
);

-- One open request per thing, so two approvals can't both act on it.
CREATE UNIQUE INDEX approvals_one_pending ON approvals (kind, campaign_id, target_id) NULLS NOT DISTINCT
    WHERE status = 'pending' AND target_id IS NOT NULL;
CREATE INDEX approvals_requested_at ON approvals (requested_at);

GRANT SELECT, INSERT, UPDATE ON approvals TO access_review_app;
