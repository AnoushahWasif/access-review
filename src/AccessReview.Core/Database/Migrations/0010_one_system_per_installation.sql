-- One system per GitHub installation (#83). The endpoint checks first, but only this index stops two
-- Admins who create one at the same moment, which would put every grant in that org up for review twice.
DO $$
DECLARE
    duplicate bigint;
BEGIN
    SELECT github_installation_id INTO duplicate
    FROM systems
    WHERE github_installation_id IS NOT NULL
    GROUP BY github_installation_id
    HAVING count(*) > 1
    LIMIT 1;
    IF duplicate IS NOT NULL THEN
        RAISE EXCEPTION 'GitHub installation % has more than one system', duplicate
            USING HINT = 'Keep one system per installation (rename or retire the others), then run migrate again.';
    END IF;
END
$$;

CREATE UNIQUE INDEX systems_one_per_installation ON systems (github_installation_id)
    WHERE github_installation_id IS NOT NULL;
