-- Schema v1: inventory (people, systems, accounts, grants) and review campaigns.
--
-- The role access_review_app must already exist. Creating roles needs more rights than the
-- migrator should have, so the database setup does it (see docs/ARCHITECTURE.md, decision 14).
--
-- The app role gets SELECT, INSERT and UPDATE on what it needs. Nothing in v1 deletes rows,
-- so no DELETE or TRUNCATE anywhere, and no DDL.

CREATE TABLE users (
    id               uuid        PRIMARY KEY,
    email            text        NOT NULL CHECK (char_length(email) BETWEEN 3 AND 320),
    normalized_email text        NOT NULL UNIQUE,
    role             text        NOT NULL CHECK (role IN ('admin', 'auditor', 'member')),
    disabled_at      timestamptz,
    created_at       timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE people (
    id           uuid PRIMARY KEY,
    employee_id  text NOT NULL UNIQUE CHECK (char_length(employee_id) BETWEEN 1 AND 256),
    email        text NOT NULL CHECK (char_length(email) <= 320),
    display_name text NOT NULL CHECK (char_length(display_name) BETWEEN 1 AND 256),
    department   text CHECK (char_length(department) <= 256),
    manager_id   uuid REFERENCES people (id),
    status       text NOT NULL CHECK (status IN ('active', 'left')),
    ended_on     date,
    user_id      uuid UNIQUE REFERENCES users (id),
    CHECK (manager_id <> id),
    -- People missing from an HR import are marked left with that day's date (S3).
    CHECK (status = 'active' OR ended_on IS NOT NULL)
);
CREATE INDEX people_email ON people (lower(email));
CREATE INDEX people_manager ON people (manager_id);

CREATE TABLE systems (
    id                     uuid        PRIMARY KEY,
    name                   text        NOT NULL UNIQUE CHECK (char_length(name) BETWEEN 1 AND 100),
    kind                   text        NOT NULL CHECK (kind IN ('github', 'csv')),
    owner_user_id          uuid        REFERENCES users (id),
    github_installation_id bigint,
    created_at             timestamptz NOT NULL DEFAULT now(),
    CHECK (kind = 'github' OR github_installation_id IS NULL)
);

-- A GitHub fetch or a CSV upload (decision 11): both are syncs.
CREATE TABLE sync_runs (
    id                   uuid        PRIMARY KEY,
    system_id            uuid        NOT NULL REFERENCES systems (id),
    source               text        NOT NULL CHECK (source IN ('github_fetch', 'csv_upload')),
    status               text        NOT NULL CHECK (status IN ('running', 'succeeded', 'failed')),
    started_at           timestamptz NOT NULL DEFAULT now(),
    finished_at          timestamptz,
    counts               jsonb       NOT NULL DEFAULT '{}',
    error                text        CHECK (char_length(error) <= 2000),
    uploaded_file_sha256 text,
    CHECK ((status = 'running') = (finished_at IS NULL)),
    CHECK ((source = 'csv_upload') = (uploaded_file_sha256 IS NOT NULL))
);
CREATE UNIQUE INDEX sync_runs_one_running_per_system ON sync_runs (system_id) WHERE status = 'running';
CREATE INDEX sync_runs_latest ON sync_runs (system_id, started_at DESC);

CREATE TABLE accounts (
    id            uuid PRIMARY KEY,
    system_id     uuid NOT NULL REFERENCES systems (id),
    -- The system's stable id (GitHub's numeric user id), so a login rename is the same account.
    external_id   text NOT NULL CHECK (char_length(external_id) BETWEEN 1 AND 256),
    login         text NOT NULL CHECK (char_length(login) BETWEEN 1 AND 256),
    email         text CHECK (char_length(email) <= 320),
    person_id     uuid REFERENCES people (id),
    -- NULL: no link yet. 'email': matched automatically. 'manual': an Admin decided, and
    -- person_id may be NULL meaning "no person, don't auto-link" (S6).
    link_source   text CHECK (link_source IN ('email', 'manual')),
    last_login_at timestamptz,
    UNIQUE (system_id, external_id),
    CHECK (link_source IS DISTINCT FROM 'email' OR person_id IS NOT NULL)
);
CREATE INDEX accounts_person ON accounts (person_id);

CREATE TABLE entitlements (
    id           uuid    PRIMARY KEY,
    system_id    uuid    NOT NULL REFERENCES systems (id),
    key          text    NOT NULL CHECK (char_length(key) BETWEEN 1 AND 256),
    display_name text    NOT NULL CHECK (char_length(display_name) BETWEEN 1 AND 256),
    privileged   boolean NOT NULL DEFAULT false,
    UNIQUE (system_id, key)
);

-- One account holding one entitlement. Removed grants keep their row (decision 11).
CREATE TABLE grants (
    id                 uuid        PRIMARY KEY,
    account_id         uuid        NOT NULL REFERENCES accounts (id),
    entitlement_id     uuid        NOT NULL REFERENCES entitlements (id),
    first_seen_sync_id uuid        NOT NULL REFERENCES sync_runs (id),
    last_seen_sync_id  uuid        NOT NULL REFERENCES sync_runs (id),
    removed_at         timestamptz,
    removed_by_sync_id uuid        REFERENCES sync_runs (id),
    UNIQUE (account_id, entitlement_id),
    CHECK ((removed_at IS NULL) = (removed_by_sync_id IS NULL))
);
CREATE INDEX grants_entitlement ON grants (entitlement_id);

CREATE TABLE campaigns (
    id           uuid        PRIMARY KEY,
    name         text        NOT NULL CHECK (char_length(name) BETWEEN 1 AND 200),
    status       text        NOT NULL CHECK (status IN ('draft', 'active', 'closed')),
    due_on       date        NOT NULL,
    created_by   uuid        NOT NULL REFERENCES users (id),
    created_at   timestamptz NOT NULL DEFAULT now(),
    activated_at timestamptz,
    closed_at    timestamptz,
    closed_by    uuid        REFERENCES users (id),
    close_reason text        CHECK (char_length(close_reason) <= 2000),
    CHECK ((status = 'draft') = (activated_at IS NULL)),
    CHECK ((status = 'closed') = (closed_at IS NOT NULL AND closed_by IS NOT NULL))
);

CREATE TABLE campaign_systems (
    campaign_id      uuid NOT NULL REFERENCES campaigns (id),
    system_id        uuid NOT NULL REFERENCES systems (id),
    snapshot_sync_id uuid NOT NULL REFERENCES sync_runs (id),
    PRIMARY KEY (campaign_id, system_id)
);

CREATE TABLE campaign_items (
    id                       uuid        PRIMARY KEY,
    campaign_id              uuid        NOT NULL REFERENCES campaigns (id),
    grant_id                 uuid        NOT NULL REFERENCES grants (id),
    -- What the reviewer saw, copied at snapshot time (decision 7).
    system_name              text        NOT NULL,
    account_login            text        NOT NULL,
    account_external_id      text        NOT NULL,
    person_id                uuid        REFERENCES people (id),
    person_display_name      text,
    person_email             text,
    person_department        text,
    person_status            text        CHECK (person_status IN ('active', 'left')),
    entitlement_key          text        NOT NULL,
    entitlement_display_name text        NOT NULL,
    privileged               boolean     NOT NULL,
    hints                    text[]      NOT NULL DEFAULT '{}',
    hint_details             jsonb       NOT NULL DEFAULT '{}',
    reviewer_user_id         uuid        NOT NULL REFERENCES users (id),
    decision                 text        CHECK (decision IN ('keep', 'revoke', 'not_reviewed')),
    reason                   text        CHECK (char_length(reason) <= 2000),
    decided_at               timestamptz,
    decided_by               uuid        REFERENCES users (id),
    UNIQUE (campaign_id, grant_id),
    CHECK ((decision IS NULL) = (decided_at IS NULL)),
    -- A person decided keep or revoke; "not reviewed" is set by closing, with no decider.
    CHECK (COALESCE(decision IN ('keep', 'revoke'), false) = (decided_by IS NOT NULL)),
    -- Keeping something privileged or flagged needs a written reason (C2).
    CHECK (decision IS DISTINCT FROM 'keep'
           OR (NOT privileged AND cardinality(hints) = 0)
           OR btrim(COALESCE(reason, '')) <> '')
);
CREATE INDEX campaign_items_reviewer ON campaign_items (reviewer_user_id, campaign_id);

CREATE TABLE remediations (
    id                  uuid        PRIMARY KEY,
    campaign_item_id    uuid        NOT NULL UNIQUE REFERENCES campaign_items (id),
    grant_id            uuid        NOT NULL REFERENCES grants (id),
    status              text        NOT NULL CHECK (status IN ('open', 'marked_done', 'verified')),
    owner_user_id       uuid        REFERENCES users (id),
    due_on              date        NOT NULL,
    marked_done_at      timestamptz,
    verified_at         timestamptz,
    verified_by_sync_id uuid        REFERENCES sync_runs (id),
    times_reopened      integer     NOT NULL DEFAULT 0 CHECK (times_reopened >= 0),
    CHECK ((status = 'verified') = (verified_at IS NOT NULL)),
    CHECK ((verified_at IS NULL) = (verified_by_sync_id IS NULL)),
    CHECK (status <> 'marked_done' OR marked_done_at IS NOT NULL)
);

-- SR10: once a campaign is closed, its items and system list can't change (decision 8).
-- Closing must therefore update the items first and flip the status last, in one transaction.
CREATE FUNCTION refuse_change_in_closed_campaign() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, public AS $$
DECLARE
    old_campaign uuid;
    new_campaign uuid;
BEGIN
    IF TG_OP <> 'INSERT' THEN
        old_campaign := OLD.campaign_id;
    END IF;
    IF TG_OP <> 'DELETE' THEN
        new_campaign := NEW.campaign_id;
    END IF;
    IF TG_OP = 'UPDATE' AND new_campaign <> old_campaign THEN
        RAISE EXCEPTION 'rows can''t move between campaigns'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    IF EXISTS (SELECT 1 FROM campaigns
               WHERE id IN (old_campaign, new_campaign) AND status = 'closed') THEN
        RAISE EXCEPTION 'campaign % is closed and can''t change', COALESCE(new_campaign, old_campaign)
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER campaign_items_frozen_when_closed
    BEFORE INSERT OR UPDATE OR DELETE ON campaign_items
    FOR EACH ROW EXECUTE FUNCTION refuse_change_in_closed_campaign();

CREATE TRIGGER campaign_systems_frozen_when_closed
    BEFORE INSERT OR UPDATE OR DELETE ON campaign_systems
    FOR EACH ROW EXECUTE FUNCTION refuse_change_in_closed_campaign();

-- A closed campaign stays closed: no reopening, renaming or deleting.
CREATE FUNCTION refuse_change_to_closed_campaign_row() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, public AS $$
BEGIN
    IF OLD.status = 'closed' THEN
        RAISE EXCEPTION 'campaign % is closed and can''t change', OLD.id
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER campaigns_frozen_when_closed
    BEFORE UPDATE OR DELETE ON campaigns
    FOR EACH ROW EXECUTE FUNCTION refuse_change_to_closed_campaign_row();

-- SR6: nobody reviews or decides on their own access. The app checks this too; this is the
-- backstop if a code path forgets.
CREATE FUNCTION refuse_self_review() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, public AS $$
BEGIN
    IF NEW.person_id IS NOT NULL AND EXISTS (
        SELECT 1 FROM people
        WHERE id = NEW.person_id AND user_id IN (NEW.reviewer_user_id, NEW.decided_by)) THEN
        RAISE EXCEPTION 'item % is about the reviewer''s own access', NEW.id
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER campaign_items_no_self_review
    BEFORE INSERT OR UPDATE ON campaign_items
    FOR EACH ROW EXECUTE FUNCTION refuse_self_review();

-- R2: only a sync verifies a removal, and once verified, that's final.
CREATE FUNCTION refuse_change_to_verified_remediation() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, public AS $$
BEGIN
    IF OLD.status = 'verified' THEN
        RAISE EXCEPTION 'remediation % is verified and can''t change', OLD.id
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER remediations_final_when_verified
    BEFORE UPDATE ON remediations
    FOR EACH ROW EXECUTE FUNCTION refuse_change_to_verified_remediation();

REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO access_review_app;
GRANT SELECT ON schema_migrations TO access_review_app;
GRANT SELECT, INSERT, UPDATE ON
    users, people, systems, sync_runs, accounts, entitlements, grants,
    campaigns, campaign_items, remediations
    TO access_review_app;
GRANT SELECT, INSERT ON campaign_systems TO access_review_app;
