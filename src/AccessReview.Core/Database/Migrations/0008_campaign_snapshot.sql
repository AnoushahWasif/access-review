-- The snapshot runs as a job after the campaign is created (decision 6), so a draft records
-- which systems it covers, and whether its items exist yet or why they couldn't be made (C1).
ALTER TABLE campaigns
    ADD COLUMN system_ids        uuid[]      NOT NULL CHECK (cardinality(system_ids) BETWEEN 1 AND 100),
    ADD COLUMN snapshot_status   text        NOT NULL DEFAULT 'pending'
                                             CHECK (snapshot_status IN ('pending', 'ready', 'failed')),
    ADD COLUMN snapshot_at       timestamptz,
    ADD COLUMN snapshot_problems jsonb       NOT NULL DEFAULT '[]',
    ADD CHECK ((snapshot_status = 'pending') = (snapshot_at IS NULL)),
    -- Only a campaign with its items can go live.
    ADD CHECK (status = 'draft' OR snapshot_status = 'ready');
