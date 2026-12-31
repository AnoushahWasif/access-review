# Architecture (v1)

Written before any code, to be agreed first. Later changes get a new numbered decision at the bottom rather than an edit to an old one.

What the app must do is in [REQUIREMENTS.md](REQUIREMENTS.md). Threats are in [THREAT_MODEL.md](THREAT_MODEL.md), and how it's tested in [TESTING.md](TESTING.md).

## Context

```mermaid
flowchart LR
    subgraph People
        AD[Admin]
        RV[Reviewers]
        AU[Auditor]
    end
    AD & RV & AU -->|HTTPS, browser| APP[access-review]
    APP -->|read-only GitHub App| GH[GitHub organisation]
    AD -->|uploads| CSV[HR export, other systems' exports]
    CSV --> APP
    RV -.->|removes access by hand| SYS[Real systems]
    APP -->|next sync checks the removal| GH
    APP -.->|reminders, if set up| ML[Mail server]
    ML -.-> RV
```

The app reads access data. It never changes anything in GitHub or any other system (decision 4).

## Components

```mermaid
flowchart LR
    B[Browser<br/>React SPA] -->|same origin<br/>cookie + CSRF header| W
    subgraph Container: web
        W[ASP.NET Core<br/>API + static SPA files]
    end
    subgraph Container: worker
        K[Worker<br/>jobs: sync, import, snapshot, verify]
    end
    W -->|app role| DB[(PostgreSQL)]
    K -->|app role| DB
    K -->|installation token| GH[GitHub REST API]
    K -.->|SMTP with STARTTLS| ML[Mail server]
    M[migrate command] -->|migrator role, at deploy only| DB
```

| Component | What it does | Built with |
|-----------|--------------|------------|
| `AccessReview.Web` | HTTP API under `/api/v1`, sign-in, authorization, serves the built SPA. Writes jobs for anything slow | ASP.NET Core minimal APIs, ASP.NET Core Identity |
| `AccessReview.Worker` | Claims jobs from the `jobs` table and runs them: GitHub sync, CSV import, campaign snapshot, remediation verification, reminder emails. Once a minute it plans the reminders that are missing (decision 22) | .NET worker service |
| `AccessReview.Core` | Domain rules, EF Core `DbContext`, connectors, import parsing, risk hints, audit log. Shared by both hosts | EF Core 10 + Npgsql, its own small RFC 4180 CSV reader |
| `web/` | The UI: reviewer queue, admin screens, auditor views | React + TypeScript, Vite, React Router, TanStack Query, Tailwind CSS. No component library: plain elements with ARIA where needed |
| PostgreSQL | All state, including the job queue and audit log | PostgreSQL 18 |
| `migrate` | Applies the numbered SQL migrations with a separate, more powerful database role. Never run by the app at startup | `AccessReview.Web migrate` (decision 17) |

The solution is three projects plus tests. There are no separate "application", "infrastructure" or "domain" layers, and no repository wrappers (decisions 2 and 3).

## Data flow: one quarter's review

```mermaid
sequenceDiagram
    actor A as Admin
    actor R as Reviewer
    actor O as System owner
    participant W as Web API
    participant K as Worker
    participant D as PostgreSQL
    participant G as GitHub
    A->>W: POST /systems/{id}/sync
    W->>D: insert job (sync)
    K->>D: claim job (SKIP LOCKED)
    K->>G: list members, owners, teams, outside collaborators
    K->>D: upsert accounts and grants, mark missing grants removed, sync run = succeeded
    A->>W: POST /campaigns (systems, due date)
    W->>D: insert campaign (draft) + job (snapshot)
    K->>D: copy every current grant into campaign_items, assign reviewers, compute hints
    A->>W: POST /campaigns/{id}/activate
    R->>W: GET /reviews/items
    R->>W: PUT /campaign-items/{id}/decision (If-Match)
    W->>D: update item + append audit event (one transaction)
    A->>W: POST /campaigns/{id}/close
    W->>D: status closed, remediation per revoke, audit event
    O->>G: removes the access by hand
    O->>W: POST /remediations/{id}/done
    A->>W: POST /systems/{id}/sync (or the scheduled one)
    K->>D: grant gone? remediation verified with this sync run : back to open
```

## Decisions

Each one records the problem, the options, the choice, what it costs, and how it's checked.

**1. One organisation per install.**
- Problem: who owns the data.
- Options: a multi-tenant SaaS, with `org_id` on every row and query filters; or one install per company.
- Choice: one install per company.
- Why: the target user is handing over a map of who holds admin everywhere, which is sensitive enough that self-hosting is a feature. Single-tenant also removes a whole class of bug (one tenant reading another's data) instead of having to test for it everywhere.
- Cost: no shared hosted demo with sign-up. Moving to multi-tenant later would mean a migration plus query filters and isolation tests.
- Check: nothing to test; noted here so nobody adds half of multi-tenancy by accident.

**2. One deployable codebase, two processes.**
- Options: microservices (sync, review, evidence); one process with background threads; or one codebase that runs as two processes.
- Choice: web and worker as two processes from one codebase.
- Why: syncs and snapshots can take minutes and must survive a web restart. Separate services would add network calls, versioning and distributed failures to an app with one database and a few hundred users.
- Check: integration tests run the worker's job handlers against the same database as the API.

**3. No repository layer over EF Core.**
- Problem: how code reaches the database.
- Options: repository and unit-of-work interfaces over EF Core; Dapper with hand-written SQL; or EF Core used directly.
- Choice: EF Core directly, with raw SQL where EF can't express it (`FOR UPDATE SKIP LOCKED`, the audit-chain lock).
- Why: `DbContext` already is a unit of work. A wrapper would mostly exist to be mocked, and mocked databases miss the bugs that matter here: constraints, triggers, concurrency, transactions.
- Cost: tests need a real Postgres (Testcontainers), so they're slower: seconds, not milliseconds.
- Check: every database-touching test runs against PostgreSQL 18 in a container.

**4. Read-only connectors. People remove access, and the app checks.**
- Options: a GitHub App with write permission that removes members after a "revoke"; or a read-only app.
- Choice: read-only.
- Why: a write-capable app holds a key that can remove everyone from the organisation. If that key is stolen, or a bug or a mistaken reviewer fires, the result is an outage. The audit value is in proving the removal happened, which a later read can do.
- Cost: someone has to do the removal by hand, and verification waits for the next sync.
- Check: a test reads the GitHub App manifest in the repo and fails if any permission other than `read` is listed. Revocation verification has its own integration tests.

**5. Cookie sessions on the same origin, not JWTs in the browser.**
- Options: JWT access tokens kept in browser storage and sent as a bearer header; a backend-for-frontend with OIDC; or an ASP.NET Core Identity cookie with the SPA served from the same origin.
- Choice: the Identity cookie (`__Host-` prefix, `HttpOnly`, `Secure`, `SameSite=Strict`, 30-minute idle and 8-hour absolute timeout), plus an anti-forgery token sent as a header on every unsafe request.
- Why: there is one first-party client, so JWTs would add token storage in reach of any XSS, refresh-token handling and no real revocation, and fix nothing. Disabling a user ends their sessions within a minute: the security stamp is re-validated every minute, not at Identity's default of 30.
- Cost: the API isn't meant for third-party clients. If one is ever needed, it gets separate tokens.
- Check: integration tests for the missing CSRF header (400), an expired session (401), a disabled user's live session (401 within a minute), and the cookie flags.

**6. Job queue in a Postgres table.**
- Options: Amazon SQS; Hangfire; an in-memory queue in the web process; or a `jobs` table claimed with `FOR UPDATE SKIP LOCKED`.
- Choice: the `jobs` table.
- Why: about four job kinds, tens of jobs a day. The job is inserted in the same transaction as the change that needs it, so a campaign can never exist without its snapshot job. With SQS that needs an outbox. The in-memory queue loses jobs on restart. Hangfire works, but brings its own schema and a dashboard that needs its own authorization.
- How it runs: each claim takes a 5-minute lease, which the worker renews every minute while the handler runs. If the job has been taken by another worker, the handler is stopped and records nothing. Lease times come from the database's clock, so workers whose clocks disagree still agree on leases (#55). Retries back off exponentially, up to 5 attempts, then the job is marked failed and shown to Admins. Every handler can run twice safely.
- Cost: about 150 lines of our own code, and polling every 2 seconds. Hangfire is the fallback if this grows (scheduling, more job kinds).
- Check: tests for two workers claiming concurrently (each job runs once), a crash before commit (the job runs again after the lease), lease renewal and a stopped handler when the job is taken, and retries and backoff.

**7. A campaign copies its data.**
- Options: items point at live grant rows; temporal tables; or each item stores a copy of what it shows.
- Choice: items store a copy (system, login, person name and status, entitlement, privileged, hints) plus the ids it came from.
- Why: the auditor's question is "what did the reviewer see when they decided". Live rows change on every sync.
- Cost: data is duplicated. That's fine at thousands of rows per quarter.
- Check: a test changes a person and a grant after the snapshot and asserts the item didn't change.

**8. Closed campaigns are frozen in the database, not just in the code.**
- Options: check `status != closed` in the service code; or add a Postgres trigger that rejects any update to `campaign_items` (and any insert or delete) once its campaign is closed.
- Choice: both checks, so the trigger catches a bug, a forgotten code path, or someone with app database credentials.
- Order on close, in one transaction: lock the campaign row, set undecided items to `not_reviewed`, create remediations, write the audit event, and only then set the status to closed. Flipping the status first would make the trigger reject the item updates.
- Check: a test runs a raw `UPDATE` through the app role against a closed campaign and expects an exception. Another closes a campaign with undecided items and checks they are `not_reviewed`.

**9. A hash-chained audit log, written in the same transaction as the change.**
- Each event stores `hash = SHA-256(prev_hash || canonical JSON of the event)`. Inserts take a transaction-level advisory lock, so the chain stays a single line under concurrency.
- The app's database role can `INSERT` and `SELECT` on `audit_events` but not `UPDATE` or `DELETE`.
- Options: a separate log service; a ledger database (Amazon QLDB, now shut down); or S3 Object Lock.
- Why: a log written in a second system can disagree with the database after a crash. A log in the same transaction can't.
- No email addresses in the log, because nothing in it can ever be erased ([#52](https://github.com/AnoushahWasif/access-review/issues/52)). Events name people by id, and the audit page looks the email up from `users` or `invitations` when it's read. `AuditLog` refuses data with a field whose name contains "email". Free-text reasons are the reviewer's own words and are kept as typed.
- Limit, stated plainly: someone with the database owner role could rewrite the whole chain consistently. That's why the evidence pack records the head hash at export time. The pack is read from a `REPEATABLE READ` snapshot without the audit lock; then, holding the lock, the export checks no event about the campaign arrived since the snapshot before writing its own, and reads again if one did (#112). Decision 24 saves the head hash outside the database too.
- Check: chain verification tests, a test that the app role's `UPDATE` is refused, and 50 concurrent writers producing one valid chain. The exact hash input is in [AUDIT_HASH.md](AUDIT_HASH.md), with `scripts/verify_evidence.py` to check a pack offline.

**10. Authorization is declared per endpoint and applied inside the query.**
- A fallback policy requires sign-in everywhere, including URLs that match no endpoint, so an anonymous caller gets 401 and can't map which routes exist.
- Every endpoint declares exactly one of `Admin`, `AdminOrAuditor`, `Reviewer`, `SignedIn` or `AllowAnonymous`. `Reviewer` means Admins and Members: deciding items uses it, because Auditors change nothing. Which items a reviewer sees is still decided by the query.
- Reviewer data is filtered in SQL (`WHERE reviewer_user_id = @me`), not loaded first and checked afterwards. Asking for someone else's item returns 404.
- Rules that depend on the item, such as never reviewing your own access, are in one handler and run again at decision time.
- Check: a test lists every endpoint from ASP.NET Core's endpoint data source and fails if any has no explicit policy. The access matrix test (`TESTING.md`) runs every endpoint as every role.

**11. Accounts keep a stable id, grants are soft-removed, and a CSV upload is a sync.**
- A CSV upload creates a `sync_run` for its system, just like a GitHub fetch. Everything below (removals, staleness, remediation verification) then works the same for both kinds of system.
- Accounts are matched on the system's stable id: GitHub's numeric user id, or the CSV `account_id`.
- When a sync no longer sees a grant, it sets `removed_at` and the sync run id. The row isn't deleted.
- Only a sync that finished successfully marks removals. A failed or partial sync changes nothing.
- Why: remediation verification needs "this grant was present, then a successful sync didn't see it".
- Check: tests for a login rename (same account), a partial sync (no removals), and a re-added grant (the same grant comes back, history kept).

**12. Risk hints are rules and one counting statistic, not a model.**
- Options: an anomaly model (isolation forest, peer-group clustering).
- Choice: rules, with each hint's reason shown to the reviewer.
- Why: a 50-person company has too little data to train or validate a model, and a reviewer can't act on "anomaly score 0.83". "Rare for team" is a plain frequency within the department with a minimum group size. It catches the most common real finding: one engineer who is somehow a billing admin.
- Cost: it misses subtler patterns. A model could be tried later on a bigger synthetic org, if it beats the rules on labelled cases.
- Check: unit tests per hint, including the edges (department of 4, exactly 20%).

**13. A plain React SPA, not Next.js.**
- There are no public pages to render on a server, and everything sits behind sign-in.
- The ASP.NET Core app serves the built files, so cookies, CSP and CORS stay simple: same origin, no CORS at all.
- Cost: no server components. Code-splitting is by route.
- Checks: type check, ESLint, Vitest and the build run locally and in CI; Playwright with axe accessibility checks runs in CI (see TESTING.md). The build targets Vite 8's default browsers: Chrome and Edge 111, Firefox 114, Safari 16.4, or newer.

**14. Migrations are applied by a separate role at deploy, never at app startup.**
- The app's role has no DDL rights, so SQL injection or a bug can't change the schema.
- `migrate` runs as a one-off container with the migrator connection string.
- Check: the integration test setup creates both roles. One test confirms the app role can't `CREATE TABLE`.

**15. Ids are UUIDv7.**
- Not sequential integers: they leak counts and invite id walking. UUIDv7 still inserts in index order, unlike v4.
- Generated with `Guid.CreateVersion7()`.

**16. Own GitHub client on `HttpClient`, not Octokit.**
- We call five endpoints. Rate-limit handling is the part that matters: primary limits, secondary limits with `Retry-After`, and `Link` pagination. It's easier to get right and test when it's our own small code.
- The GitHub App JWT is signed with `System.Security.Cryptography`, using a private key read from a file path, never an environment variable string.
- Check: tests run against recorded responses, including 403 secondary-rate-limit and 401 bad-key responses.

**17. Hand-written SQL migrations instead of EF Core migrations (replaces the EF part of 14, day 3).**
- Problem: most of this schema is what EF Core migrations can't express or generate: the closed-campaign triggers, role grants, partial unique indexes and check constraints. Generating EF migrations also needs the `dotnet ef` tool on a developer machine, and this project builds .NET only in CI.
- Options: EF Core migrations with raw SQL blocks for the rest; DbUp; or numbered `.sql` files with our own small runner.
- Choice: numbered files (`0001_initial.sql`, ...) embedded in `AccessReview.Core`, applied by `AccessReview.Web migrate`. Each file runs in its own transaction under a Postgres advisory lock, and is recorded in `schema_migrations` with its SHA-256. The runner refuses to start if an applied file was edited, or if the database has a migration this build doesn't know. DbUp would do most of this but doesn't check that applied scripts are unchanged.
- Cost: EF Core no longer diffs the model against the schema. Mapping mistakes would show up at runtime, so a test maps every entity and reads one row of each through the app role. Scripts can't use statements that refuse to run in a transaction (`CREATE INDEX CONCURRENTLY`).
- Still true from 14: migrations run only from the `migrate` command with the migrator connection string, never at app startup, and the app role has no DDL rights.
- Check: runner tests for order, rerun, a failing file rolling back completely, an edited file, a database ahead of the build, and two runners at once.
- Later (#20): the lock is taken with `pg_try_advisory_lock` every 250 ms up to a deadline (2 minutes, or `Migrate:LockWaitSeconds`), not `pg_advisory_lock`, which has no time limit. A hung run, or a killed client whose session Postgres hasn't reaped, used to leave the next deploy's migrate waiting forever with no message; now it exits 1 with "Another migration is running". Tested by holding the lock on a second connection.

**18. ASP.NET Core Identity's EF Core store, on our own tables (day 4).**
- Problem: sign-in needs password hashing, lockout, security stamps, TOTP keys and recovery codes.
- Options: write our own user store over Npgsql (about 40 methods across 8 store interfaces); use Identity's EF Core store with its default `AspNetUsers` tables; or use its store mapped onto our snake_case tables.
- Choice: Identity's `IdentityUserContext` (no role tables: the role is a column, decision 10), mapped onto `users`, `user_claims`, `user_logins` and `user_tokens`, created by `0002_identity.sql`. Phone columns are left out of the model. Ids are UUIDv7 set in the constructor.
- Password rules follow NIST SP 800-63B: 12 to 128 characters, at least 4 different characters, not on a list of about 30,000 common passwords of 12+ characters (SecLists, pinned commit and hash, see NOTICE), and not containing the email's name. No "must contain a digit and a symbol" rules.
- Cost: Identity's columns we don't use (`email_confirmed`, `user_logins`) sit in the schema. By default Identity stores the TOTP key and recovery codes as plain text in `user_tokens`. Since #29 `AppUserStore` seals the key (AES-GCM) and keeps only an HMAC of each recovery code, both bound to the user's id. The key comes from a file (`App:SecondFactorKeyPath`), not the database, because data protection's keys are in the database and would be read along with the tokens. Plaintext or unsealable values read as "no key", and a user with TOTP on is always asked for the code, so a lost key file locks TOTP users out rather than letting them in with a password alone. `reset-totp` gets the first Admin back in. The key can be replaced: the app reads with any key in `App:OldSecondFactorKeyPaths` and writes with the current one, and `reseal-second-factor` moves the stored keys over ([#188](https://github.com/AnoushahWasif/access-review/issues/188)). Stored values carry no key id, because AES-GCM already refuses the wrong key.
- Check: a test walks every property in the EF model and fails if its column is missing from the migrated schema. A round-trip test creates a user, an authenticator key, recovery codes and a claim through the app role.

**19. The local stack serves HTTPS too (day 15).**
- Problem: every cookie is `Secure` with the `__Host-` prefix (decision 5), and ASP.NET Core's anti-forgery refuses plain-HTTP requests when its cookie is `Secure`. A plain `http://localhost` stack can't sign anyone in.
- Options: relax the cookie rules in a "local" mode; put a TLS proxy in front (forwarded headers are read only from proxies listed in `App:TrustedProxies`, #12); or have Kestrel serve HTTPS with a local certificate.
- Choice: Kestrel serves `https://localhost:8443` with a self-signed certificate from `scripts/dev-cert.sh` (90 days, `localhost` and `127.0.0.1`). It's mounted read-only at runtime, gitignored, and never in an image. The cookie rules are the same everywhere, so there's no mode in which they're weaker.
- Cost: the browser warns once. Scripts set `NODE_EXTRA_CA_CERTS` to trust the certificate; Playwright's browser ignores the warning, because it can't be given a CA.
- Check: CI's smoke test calls `/health/live` with `curl --cacert`, so the certificate is checked, not skipped.

**20. Seed data goes in through the public API, never straight into the database (day 15).**
- Problem: demos and end-to-end tests need a realistic company: people, systems, grants, logins and an active campaign.
- Options: SQL inserts, a `seed` command in the app with database access, or a script that uses the API the way an admin would.
- Choice: `web/seed` generates a synthetic company (fixed seed, `example.test` addresses) and loads it through the API. It accepts the `bootstrap-admin` setup link with TOTP enrolment, invites the other logins, uploads the CSV files, and creates and activates a campaign. The app has no seeding back door and no known-password accounts.
- Cost: seeding takes about a minute, mostly waiting out the 10-a-minute sign-in limit, and it needs an empty install with a fresh setup link.
- Check: CI seeds the Compose stack with it before the Playwright tests, so the imports, the worker, the reviewer rule and the snapshot all run on generated data every time.

**21. Accepted scan findings expire (day 15).**
- Problem: Trivy can flag an OS package we can't fix yet, for example when the base image hasn't been rebuilt with Ubuntu's fix. Then every build fails until the publisher acts.
- Choice: an accepted finding goes in `.trivyignore` with the reason and an `exp:` date, usually two weeks. After that date it fails the build again. Dependabot watches the base image digests, so the publisher's rebuild arrives as a pull request.
- Check: the CI log says "Some vulnerabilities have been ignored" for each image, and every other count is zero.

**22. Reminders are worked out from the campaigns, not triggered by events ([#6](https://github.com/AnoushahWasif/access-review/issues/6)).**
- Problem: reviewers need a nudge when a campaign starts, 3 days before it's due and when it's overdue. Reviewers change mid-campaign, and mail servers go down.
- Options: queue three delayed jobs per reviewer at activation, which every reassignment, close and disabled user would then have to undo; or compare who should have been told with who has been.
- Choice: once a minute the worker works out the one message each active campaign calls for now, and adds a `reminders` row for every reviewer with open items who doesn't have it. The unique key (campaign, user, kind) makes each go out once. An ordinary job sends it, after checking again that it's still needed.
- A campaign that's already late when mail is first set up sends only "overdue", not all three. Date-based ones go out from 8 in the morning where the organisation is.
- If a job gives up after its five attempts, the reminder gets a new job an hour later, for up to a day.
- Mail goes through .NET's own SMTP client, so there's no new package.
- Cost: no port 465 (TLS from the first byte), only STARTTLS. If the worker dies right after sending, that email goes out twice, with the same Message-ID. A reviewer who finishes and is then given more items in the same stage isn't told again until the next one.
- Check: tests run a month of a campaign day by day, take the mail server down, and plan from eight workers at once. CI's Compose stack sends a real email to Mailpit.

**23. A held action is run again on approval, not patched in afterwards ([#3](https://github.com/AnoushahWasif/access-review/issues/3)).**
- Problem: one Admin can bend a review alone, by moving items to a friend, closing early, or adding a fake auditor.
- Options: let the second Admin confirm after the fact; approve first and let the requester run it; or save the request and run it when it's approved.
- Choice: the third. Each action does all its checks, then asks `ApprovalGate` just before its first change. If approval is needed, the gate saves an `approvals` row and the endpoint answers 202. Approving calls the same action from the start as the Admin who asked, so there's no second, weaker path.
- Inviting or promoting an Admin or Auditor is held too. Otherwise one Admin could create a second account and approve themselves.
- With only one Admin the action is refused. An exception would make disabling the other Admins the way around it.
- The switch is a server setting, off by default, so an Admin can't flip it and a new install with one Admin works.
- The reason and an invited email stay in the `approvals` row. The audit log gets ids only (decision 9).
- Cost: approvals run one at a time, under the lock user changes use. A request can go stale and has to be made again.
- Check: tests try the ways around it (approving your own, disabling the others, promoting a disabled user first), approve and withdraw at the same moment, and change the facts between asking and approving.

**24. The audit head is saved to files outside the database ([#4](https://github.com/AnoushahWasif/access-review/issues/4)).**
- Problem: whoever owns the database can change an event and recompute every hash after it. The chain then looks fine.
- Options: write to S3 with Object Lock from the app; send the hash to a timestamping service; or write a small file a day to a folder.
- Choice: files. One a day, never replaced, and the chain check compares the log with all of them. A folder can be a network share, a mounted bucket or something copied to write-once storage, so the app needs no cloud account or new package.
- A file that can't be read counts as a problem, not as missing. The worker also compares the last saved hash before writing the next, and logs a critical message if the log no longer has it.
- Cost: how strong this is depends on who can write to the folder, which the app can't check. Events since the last file aren't covered. Restoring an older backup looks like tampering, because the log really did lose events.
- Check: a test rewrites the whole log consistently as the database owner. The chain check alone passes, and the comparison fails. CI's stack saves one and reads it back in the browser.

## Database schema

```mermaid
erDiagram
    people ||--o{ people : manages
    people ||--o| users : "is (optional)"
    systems ||--o{ accounts : has
    systems ||--o{ entitlements : defines
    systems ||--o{ sync_runs : has
    people ||--o{ accounts : "linked to"
    accounts ||--o{ grants : holds
    entitlements ||--o{ grants : "granted as"
    campaigns ||--o{ campaign_items : contains
    campaign_items ||--o| remediations : "revoke creates"
    users ||--o{ campaign_items : reviews
    campaigns ||--o{ reminders : "sends"
    users ||--o{ reminders : gets
    campaigns ||--o{ approvals : "asked about"
    users ||--o{ approvals : "asks, decides"
```

| Table | Key columns | Constraints that matter |
|-------|-------------|-------------------------|
| `users` (+ Identity tables) | id, email, role (`admin`, `auditor`, `member`), disabled_at, totp enabled, no_person | Unique email (case-folded) |
| `invitations` | id, email, role, token_hash, expires_at, used_at, created_by | Token stored only as SHA-256 |
| `people` | id, employee_id, email, display_name, department, manager_id, status (`active`, `left`), ended_on, user_id | Unique employee_id. Manager FK. Loops refused at import |
| `systems` | id, name, kind (`github`, `csv`), owner_user_id, github_installation_id | Unique name |
| `sync_runs` | id, system_id, source (`github_fetch`, `csv_upload`), status (`running`, `succeeded`, `failed`), started_at, finished_at, counts, error, uploaded_file_sha256 | At most one `running` per system (partial unique index) |
| `accounts` | id, system_id, external_id, login, email, person_id, link_source (`email`, `manual`), last_login_at | Unique (system_id, external_id) |
| `entitlements` | id, system_id, key, display_name, privileged | Unique (system_id, key) |
| `grants` | id, account_id, entitlement_id, first_seen_sync_id, last_seen_sync_id, removed_at, removed_by_sync_id | Unique (account_id, entitlement_id) |
| `campaigns` | id, name, status (`draft`, `active`, `closed`), due_on, system_ids, created_by, activated_at, closed_at, closed_by, close_reason | |
| `campaign_items` | id, campaign_id, grant_id, the copied fields, hints (text[]), hint_details (jsonb), reviewer_user_id, decision (`keep`, `revoke`, `not_reviewed`), reason, decided_at, decided_by | xmin used as the concurrency token. Trigger: no change once the campaign is closed. Check: keep on a flagged item needs a reason |
| `remediations` | id, campaign_item_id, grant_id, status (`open`, `marked_done`, `verified`), owner_user_id, due_on, marked_done_at, verified_at, verified_by_sync_id, times_reopened | One per item |
| `audit_events` | seq (bigint identity), id, at, actor_user_id, action, target_type, target_id, data (jsonb), prev_hash, hash | App role: INSERT and SELECT only |
| `reminders` | id, campaign_id, user_id, kind (`started`, `due_soon`, `overdue`), created_at, job_id, sent_at | Unique (campaign_id, user_id, kind). No address: it's read from `users` when sending |
| `approvals` | id, kind, campaign_id, target_id, details (jsonb), reason, requested_by, requested_at, expires_at, status (`pending`, `approved`, `rejected`, `withdrawn`, `expired`), decided_by, decided_at | One pending per kind and target. Check: the Admin who approves or rejects isn't the one who asked |
| `jobs` | id, kind, payload (jsonb), status, attempts, run_after, locked_until, locked_by, last_error | Partial index on runnable jobs |

All timestamps are `timestamptz` in UTC. All text from imports is length-capped on the way in.

**25. Company sign-in is linked from inside a session, never matched by email ([#5](https://github.com/AnoushahWasif/access-review/issues/5)).**
- Problem: people should be able to sign in through the company's identity provider, so that someone removed there loses access here.
- Options for finding the right login: match the email the provider sends, let an Admin type in an identifier, or have the person link it themselves while signed in.
- Choice: the third. At some providers a person can edit their own email, so matching on it would let one person walk into another's login. The app asks the provider only for `openid` and stores its issuer and its id for the person.
- Linking asks for the password, and a code from anyone with an authenticator app. An open session alone isn't enough to attach someone else's company account.
- Once linked, the password no longer signs that person in. Otherwise removing them at the provider would change nothing.
- An authenticator code is still asked for. Providers don't reliably say whether they asked for a second factor, and Admins must have one.
- Any OpenID Connect provider works, through ASP.NET Core's own handler: authorization code with PKCE and a client secret read from a file. The return address comes from `App:PublicUrl`.
- The two cookies for the trip are `SameSite=Lax`, because the browser comes back from another site. The session cookie stays `Strict`.
- Someone new can join with the company account straight from their invitation, and has no password ([#241](https://github.com/AnoushahWasif/access-review/issues/241)). Whoever holds the link picks the company account, as they would pick the password. Admins can't: they need a password and an app for when the provider is down.
- An authenticator reset link asks for the account's password. For someone who has none, it sets one. That one link covers being unlinked, becoming an Admin, and the `Sso` settings being taken away. Unlinking someone without a password returns the link at once.
- Cost: anyone who already had a password has to link once. An open session outlives removal at the provider, by 8 hours at most.
- Check: tests play the provider and get each part of the token wrong in turn, open the callback in another browser, and present the right email with the wrong identity.

## API contract (v1)

Base path `/api/v1`, JSON in and out. Errors use RFC 9457 problem details, with a `traceId` and no stack traces. The OpenAPI document is generated from the code at `/openapi/v1.json` (Admin only outside development).

| Method and path | Who | Notes |
|-----------------|-----|-------|
| `POST /auth/login` | anyone | Email + password. Then `POST /auth/totp` when TOTP is on. Lockout after 5 failures for 15 minutes. The same error for an unknown email and a wrong password |
| `GET /auth/methods` | anyone | `sso`: the name for the company sign-in button, or null when it's off |
| `POST /auth/sso/start` | anyone | `{ next? }` → `{ url }`, the provider's address for the browser to go to. 404 when off, 502 if the provider can't be reached. The provider sends people back to `/signin-oidc`, which redirects to the sign-in page with the outcome |
| `POST /auth/sso/link` | signed in | `{ password, code? }` → `{ url }`, to link your company account. Wrong ones count towards lockout. 409 if one is linked already |
| `POST /auth/logout` · `GET /auth/me` | signed in | `me` returns id, email, role and the anti-forgery token |
| `POST /invitations` | Admin | `{ email, role }` → 201 `{ link, expiresAt }`, shown once. 409 if the email has an account. The link is `{PublicUrl}/accept#token=...` |
| `GET /auth/recovery-codes` | signed in | How many of your recovery codes are left. Never the codes |
| `POST /auth/recovery-codes` | signed in | `{ code }`, a current authenticator code → 10 new codes, shown once. The old ones stop working. 409 without an authenticator app. Wrong codes count towards lockout |
| `GET /invitations` | Admin | Pending links only (unused, unexpired, not revoked): id, email, role, whether it's a TOTP reset link, who sent it, when it expires. Never the token |
| `POST /invitations/{id}/revoke` | Admin | → 204. Moves the link's expiry to now and audits `invitation.revoked`; the link then gets the same 404 as any unusable one. 404 if it was already used, expired or revoked. Accepting an invitation also revokes any other pending invitations for the same email ([#33](https://github.com/AnoushahWasif/access-review/issues/33)) |
| `POST /invitations/preview` | anyone with a token | `{ token }` → email, role, whether TOTP is required, whether the link sets a password or asks for the current one, a server-picked TOTP secret and its sealed enrolment. 404 for unknown, used and expired alike |
| `POST /invitations/accept` | anyone with a token | `{ token, password, enrolment?, code? }` → 201. Claims the token, creates the user and enrols TOTP in one transaction, and returns 10 recovery codes if it enrolled an app. Any failure leaves the link usable |
| `POST /invitations/sso` | anyone with a token | `{ token }` → `{ url }`, to join with the company account. The account is made on the way back, which lands on the sign-in page, or on `/accept?sso=...` if it failed. 409 for an Admin invitation or a reset link. 404 when off |
| `GET /users` · `PATCH /users/{id}` | Admin | Change role or disable. An Admin can't change their own role or disable themselves |
| `PUT /users/{id}/person` | Admin | `{ employeeId }` links the login to that person, `{ noPerson: true }` says it has none, and email matching then leaves it alone. Not your own login. 409 if the person already has another login. Returns how many open items are now about the reviewer's own access |
| `POST /users/{id}/sso-unlink` | another Admin | Removes the link and ends their sessions → `{ user, setupLink }`. Their password works again. `setupLink` is null unless they have none, and is shown once |
| `POST /people/import` | Admin | multipart `people.csv` (≤ 5 MB, ≤ 50,000 rows) → 202 + job id |
| `GET /people` | Admin, Auditor | Paged, with filters |
| `GET /systems` · `POST /systems` | Admin (read: Auditor too) | |
| `PATCH /systems/{id}` | Admin | `{ "ownerUserId": id \| null }`. The owner must be active and not an Auditor. Open remediations keep their owner; later closes use the new one. Audited as `system.owner_changed` |
| `POST /systems/{id}/sync` | Admin | GitHub systems → 202 + job id. 409 if a sync is already running |
| `POST /systems/{id}/import` | Admin | CSV systems, same limits as people → 202 |
| `GET /systems/{id}/sync-runs` | Admin, Auditor | |
| `GET /accounts?unlinked=true` · `?undecided=true` | Admin | `undecided` leaves out accounts an Admin marked as nobody's, and adds a suggested person when the login fits exactly one |
| `PUT /accounts/{id}/person` | Admin | `{ employeeId }` or `{ personId }` links by hand, `{ personId: null }` says it's nobody's, `{ automatic: true }` goes back to email matching |
| `GET /jobs/{id}` | Admin | Status and error for the job pages |
| `POST /campaigns` | Admin | Name, system ids, due date → 202 + campaign id. Draft until the snapshot job finishes |
| `GET /campaigns` · `GET /campaigns/{id}` | Admin, Auditor | Progress per reviewer and per system. Each reviewer has `lastReminder` (kind and time, or null) and `reminderFailing` |
| `GET /campaigns/{id}/items` | Admin, Auditor | Paged, with filters |
| `POST /campaigns/{id}/reassign` | Admin | `{ fromUserId, reviewerUserId, reason }` moves all of one reviewer's open items → how many moved. Decided items stay. One audit event per item. 409, with nothing moved, if any item is the new reviewer's own access |
| `PUT /campaigns/{id}/items/{itemId}/reviewer` | Admin | Reason required. Self-review check. 409 if the new reviewer isn't linked to an HR record or marked as having none |
| `POST /campaigns/{id}/activate` | Admin | Draft → active. 409 while a reviewer is disabled, or isn't linked to an HR record or marked as having none |
| `POST /campaigns/{id}/close` | Admin | With an optional reason (required if items are undecided). 409 if already closed |
| `GET /approvals` | Admin, Auditor | `required` says whether the setting is on. Then what's waiting and the last 50 settled |
| `POST /approvals/{id}/approve` | another Admin | Runs the action. 200, with the link if it was an invitation. 409 if it's your own, settled, expired, or no longer fits. With the setting on, the actions it covers answer 202 `{ approvalId, expiresAt }` until then |
| `POST /approvals/{id}/reject` | Admin | Rejects, or withdraws your own |
| `GET /reviews/items` | any member | Only my items: `?campaignId=&state=open\|decided&page=` |
| `PUT /reviews/items/{id}/decision` | the assigned reviewer | `{ "decision": "keep" \| "revoke", "reason": "..." }` with `If-Match: <etag>` → 200 + new etag. 404 if not mine. 409 if stale or closed. 422 if the reason is missing |
| `POST /reviews/items/bulk-keep` | the assigned reviewer | `{ "itemIds": [...] }` (≤ 200) → all or nothing. 422 names the flagged items |
| `GET /remediations` | Admin, Auditor, owner | Owners see their own. `needsOwner` is true for an open one with no owner or a disabled owner, which nobody could mark done |
| `POST /remediations/{id}/done` | the system owner | → `marked_done`. Only a sync can make it `verified` |
| `PUT /remediations/{id}/owner` | Admin | `{ ownerUserId, reason }` → the new owner, an enabled Admin or member who isn't the person losing the access. Audited as `remediation.reassigned`. 409 once verified ([#103](https://github.com/AnoushahWasif/access-review/issues/103)) |
| `GET /campaigns/{id}/evidence` | Admin, Auditor | Closed campaigns only → `application/zip` |
| `GET /audit-events` · `GET /audit-events/verify` | Admin, Auditor | `verify` also returns `anchors`: how many saved hashes match, the latest, and any problems. Null if none are kept. Each event carries `actorEmail`, `targetEmail` when the target is a user or an invitation, and `dataEmails` for the data fields that hold user ids (an owner change's and a reassignment's `from` and `to`, an accepted invitation's `userId`). Looked up when read, never stored in the log |
| `GET /health/live` · `GET /health/ready` | anyone | No details beyond up or down |

Example decision:

```http
PUT /api/v1/reviews/items/01937a6e-6b8c-7c2f-9a41-3f1d2e8b5c10/decision
If-Match: "a1b2c3"
X-XSRF-TOKEN: ...
Content-Type: application/json

{ "decision": "keep", "reason": "On-call for billing incidents until March" }
```

```http
HTTP/1.1 200 OK
ETag: "a1b2c4"

{ "id": "01937a6e-...", "decision": "keep", "reason": "On-call for billing incidents until March",
  "decidedAt": "2027-01-14T10:22:31Z", "decidedBy": "01937a5f-..." }
```

## Configuration and secrets

- Settings come from `appsettings.json`, overridden by environment variables. `.env.example` lists every name with fake values.
- Secrets in development: `dotnet user-secrets` (kept outside the repo). In containers: environment variables or mounted files.
- The GitHub App private key is read from a file path (`GitHub__PrivateKeyPath`), never logged, never sent to the browser.
- The identity provider's client secret is read from a file (`Sso__ClientSecretPath`). With no `Sso` settings, company sign-in is off.
- The mail password is read from a file too (`Mail__PasswordPath`). With no `Mail__Host`, the worker sends no email.
- Two connection strings: `ConnectionStrings__App` (web, worker) and `ConnectionStrings__Migrator` (migrate only).
- Settings are validated at startup, and the app refuses to start with any of: a missing connection string, a non-HTTPS public URL outside development, a GitHub key file that's readable but not a valid RSA key, or half-finished mail or company sign-in settings.

## Logs and health

- Structured JSON logs to stdout with a request id on every line. Never logged: passwords, tokens, cookies, invitation links, the GitHub key, CSV contents. A test sends known secret values through the main flows and searches the captured logs for them.
- `/health/live` (process up) and `/health/ready` (database reachable, migrations at the expected version).
- Job failures and sync failures show on the Admin screen as well as in logs.
- OpenTelemetry traces are a later step.

## Deployment

- **`docker compose up`** runs postgres, migrate, web, worker and Mailpit, which catches the stack's email (`compose.yaml`).
  - migrate is the web image run with `migrate` and only the migrator's connection string. web and worker start only after it exits 0.
  - Postgres creates the two roles from `.env` on first start (`deploy/postgres/init-roles.sh`) and isn't published to the host.
  - The app is on `https://localhost:8443` (decision 19).
- **Images:** one multi-stage `Dockerfile` with two targets, `web` and `worker`.
  - The bases are chiseled Ubuntu images for ASP.NET and the .NET runtime, pinned by digest, with no shell and no package manager.
  - Both run as the non-root `app` user, with a read-only root filesystem, every capability dropped, and `no-new-privileges`.
- **CI:** builds both images, scans them with Trivy (fixable HIGH or CRITICAL findings fail, decision 21), starts the stack, smoke-tests it, seeds it (decision 20) and runs the Playwright tests.
- A hosted demo on AWS is optional and needs approval for the cost. [DEPLOYMENT.md](DEPLOYMENT.md) compares one EC2 instance running Compose (about $17.50 a month) with EC2 plus RDS (about $31.50), with sources. Nothing is deployed.

## Plan

One plan-day per PR. Each day ends with its tests passing in CI.

| Day | Work |
|-----|------|
| 1 | This design: requirements, architecture, threat model, testing strategy |
| 2 | Solution scaffold (Web, tests), lint and format rules, CI (build, test, Gitleaks, Semgrep, NuGet audit). Core and Worker come with their first real code, Compose with the Dockerfiles |
| 3 | Core project, SQL migration runner (decision 17), schema 0001, the two database roles, closed-campaign triggers, Testcontainers test base |
| 4 | Sign-in: Identity, cookie settings, CSRF, lockout, TOTP, `bootstrap-admin`, invitations |
| 5 | Authorization policies, the endpoint inventory test, the access matrix test skeleton |
| 6 | Audit log with hash chain and verification, the job queue, the Worker project and its loop |
| 7 | CSV parsing with limits, people import (loops, the mass-leaver guard), CSV system import |
| 8 | GitHub App client: JWT, installation token, pagination, rate limits, recorded-response tests |
| 9 | GitHub sync into accounts and grants, soft removal, account linking |
| 10 | Campaigns: snapshot job, reviewer assignment, risk hints, activate |
| 11 | Decisions: If-Match, bulk keep rules, reassignment, close, remediations |
| 12 | Remediation verification on sync. Evidence ZIP with CSV neutralising and manifest |
| 13 | Web: app shell, sign-in, reviewer queue (keyboard-first, phone width) |
| 14 | Web: admin screens (systems, imports, campaigns, progress), auditor views |
| 15 | Playwright end-to-end tests with axe, Dockerfiles, Docker Compose, Trivy, synthetic seed data generator |
| 16 | README with screenshots, deployment guide, case study, interview notes, test report |
