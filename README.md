# access-review

[![CI](https://github.com/AnoushahWasif/access-review/actions/workflows/ci.yml/badge.svg)](https://github.com/AnoushahWasif/access-review/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

Quarterly user access reviews for small teams. It pulls who has access to what from GitHub and CSV exports, asks each manager to keep or revoke every grant, checks on the next sync that revoked access is really gone, and gives auditors an evidence pack they can verify.

SOC 2 and ISO 27001 both ask for periodic access reviews. At a 20 to 200 person company this usually means emailing managers a spreadsheet, chasing replies and screenshotting the result. Reviews get rubber-stamped, and nobody checks that a "remove" was actually done. This app does that loop end to end, with the checks a reviewer would otherwise skip.

![A reviewer's queue: each grant grouped by person, with Keep and Revoke](docs/images/review-queue.png)

All data in the screenshots is synthetic (every address is under `example.test`). The screenshots are taken by the Playwright run in CI, against the real app.

## What it does

- **Imports** people and managers from an HR CSV, and grants from GitHub (a read-only GitHub App) or a CSV per system. An upload that would remove more than 20% at once needs confirming: that's more often a cut-off export than a clean-up.
- **Campaigns** freeze a snapshot of every grant in the chosen systems. Each grant goes to one reviewer: the person's manager, then the system owner, then an admin. Nobody reviews their own access.
- **Risk hints with their reasons:** "Left the company on 2026-11-30", "No sign-in for 248 days", "2 of 14 in Engineering have this", no owner, privileged, outside collaborator. Keeping a flagged or privileged grant needs a written reason, and bulk keep is only offered for grants with no hints.

  ![A flagged item asking for a reason before it can be kept](docs/images/reason-required.png)

- **Keyboard first, usable on a phone:**
  - `j`/`k` move, `y` keeps, `n` revokes, `x` selects.
  - Two reviewers deciding the same item get a clear "someone changed this" message instead of a silent overwrite.
- **Closing a campaign:**
  - Open items become "not reviewed", never kept.
  - Every revoke becomes a remediation for the system owner, due in 14 days.
  - The next sync marks it verified when the grant is gone, or reopens it when "done" was claimed but the access is still there.
  - The Remediations page shows owners their removals to mark done. Admins hand one to a new owner, with a reason, when its owner was disabled.
- **A hash-chained audit log:** an edited, deleted or reordered event is detected at that event. Auditors can check the chain from the app.
- **The evidence ZIP for auditors** holds the items, remediations, audit events, reviewer pace and reassignments, plus a manifest with each file's hash and the chain's head. `scripts/verify_evidence.py` checks a pack offline with plain Python ([how](docs/AUDIT_HASH.md)). CSV cells starting with `=`, `+`, `-` or `@` are defused for spreadsheets.

| Campaign progress | Audit log after a chain check | Phone, 375 px |
|---|---|---|
| ![Campaign progress by reviewer and by system](docs/images/campaign-progress.png) | ![Audit log with the chain checked as intact](docs/images/audit-log.png) | ![The review queue on a phone](docs/images/review-queue-phone.png) |

## Stack

- **API and worker:** ASP.NET Core on .NET 10 (minimal APIs, Identity with TOTP), EF Core with Npgsql, PostgreSQL 18.
- **Web:** React 19 and TypeScript, Vite, React Router, TanStack Query, Tailwind CSS. It's served by the API from the same origin, so no CORS.
- **Tests:** xUnit with Testcontainers (a real PostgreSQL), Vitest and Testing Library, Playwright with axe.
- **Delivery:** Docker (chiseled images, non-root), Docker Compose, and GitHub Actions running Gitleaks, Semgrep, Trivy, NuGet audit and npm audit.

## Architecture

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
    M[migrate command] -->|migrator role, at deploy only| DB
```

- **Slow work goes through a jobs table** in PostgreSQL. The web app writes a job, and the worker claims it, runs it and records the outcome.
- **Two database roles.** The app role can't change the schema or edit the audit log. Migrations run separately with the migrator role, never at app start.
- **Closed means closed.** A trigger refuses any change to a closed campaign's items, even from SQL.

The full design is in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md): 24 recorded decisions, each with what was chosen and what it costs. The STRIDE threat model is in [docs/THREAT_MODEL.md](docs/THREAT_MODEL.md).

## Quick start

Needs Docker, Node 22.22.2 or a later 22.x, and `openssl` (Git Bash has it on Windows).

```bash
scripts/dev-cert.sh                  # a localhost certificate in .certs/ (gitignored)
cp .env.example .env                 # fill in three passwords, e.g. openssl rand -hex 24
docker compose up -d --build         # postgres, migrate, web, worker, mailpit
docker compose run --rm web bootstrap-admin --email admin@example.test
```

Open the setup link it prints to create the first admin in the browser, with an authenticator app. Admins invite everyone else from the Users page.

For a demo with data, give the link to the seed instead. It accepts the link through the API and loads a synthetic company:

```bash
cd web && npm ci
SEED_PASSWORD='<12+ characters>' NODE_EXTRA_CA_CERTS=../.certs/localhost.crt \
  npm run seed -- --setup-link '<the link>' --campaign
```

Open https://localhost:8443. The browser warns about the self-signed certificate once. The seed prints every account it made, and the admin's TOTP key to add to an authenticator app. All accounts use `SEED_PASSWORD`.

Running the tests: [docs/TESTING.md](docs/TESTING.md), and which test proves which requirement: [docs/TEST_REPORT.md](docs/TEST_REPORT.md). Running it somewhere real, with two AWS options and their prices: [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md). How it was built and what went wrong: [docs/CASE_STUDY.md](docs/CASE_STUDY.md).

## Project structure

```
src/AccessReview.Core     rules, EF Core model, SQL migrations, imports, GitHub client, risk hints, audit chain, evidence
src/AccessReview.Web      the HTTP API, sign-in, the migrate, bootstrap-admin, reset-totp and reseal-second-factor commands; serves the web app
src/AccessReview.Worker   runs jobs: imports, GitHub syncs, campaign snapshots, reminder emails
tests/AccessReview.Tests  unit and integration tests, including the access matrix
web/src                   the React app
web/seed                  the synthetic company and its loader
web/e2e                   Playwright tests and screenshots
deploy/, compose.yaml     Postgres roles and the local stack
docs/                     requirements, architecture, threat model, testing, test report, deployment, case study
```

## Results

From CI, 17 Dec 2026 (details and commits in [docs/TESTING.md](docs/TESTING.md#results)):

- **593 .NET tests pass**, against a real PostgreSQL. They include an access matrix that sends every endpoint every kind of caller (anonymous, admin, auditor, the assigned reviewer, another reviewer, the person whose access it is, a disabled user) and checks the status code. Another test fails the build if a new endpoint has no access rule.
- **161 Vitest tests and 24 Playwright tests pass**, plus 6 screenshot captures. axe found no serious or critical accessibility problems on the 12 pages it checks.
- **Trivy:** no fixable HIGH or CRITICAL vulnerabilities in either image, except one libc6 finding in Microsoft's base image, accepted until 24 Dec 2026 while a rebuild is pending.
- **Seed:** the synthetic company (120 people, 317 grants across 5 systems) loads through the public API in about a minute. Most of that is waiting out the sign-in rate limit.

## Limitations

- **Losing the second-factor key file locks out everyone with an authenticator app.** It's kept outside the database on purpose ([#29](https://github.com/AnoushahWasif/access-review/issues/29)), so back it up separately. It can be replaced without anyone enrolling again, but if it's lost, each user has to be reset with `reset-totp`.
- **GitHub's member API gives no email or last sign-in.** So an Admin links each GitHub account to a person on the system's page. The app suggests a person when the login fits one name, but never links on a name alone. GitHub accounts never get the dormant hint.
- **Logins and HR records:** a login is matched to its person by exact email. If the addresses differ, an Admin has to link them on the Users page. Until then the self-review check can't recognise that person, so a campaign with them as a reviewer won't start, and nobody can move items to them. Marking someone as having no HR record is an Admin's word: the app can't check it. A person can have only one login.
- **Reminder emails** need a mail server that offers STARTTLS (usually port 587). Without one, reminders are on screen only.
- **Two-person approval is off until you turn it on** with `App__RequireApproval`, because it needs two Admins. It stops one Admin acting alone, not two who agree to cheat.
- **Copies of the audit log's hash are only as safe as the folder they're in.** The worker saves one a day outside the database, so a full rewrite of the log shows up. The local stack keeps them on the same machine, which proves nothing against someone who controls that machine. Copying them to write-once storage is up to whoever runs it ([#4](https://github.com/AnoushahWasif/access-review/issues/4)).
- **Company sign-in** has only been tested against a stand-in provider, not Entra ID, Google or Okta. People with a password link their account once. New Members and Auditors can join with it directly, but Admins always set a password and an authenticator app.
- **Not built:** passkeys ([#7](https://github.com/AnoushahWasif/access-review/issues/7)). Smaller follow-ups are in the [open issues](https://github.com/AnoushahWasif/access-review/issues).
- **Testing and deployment:**
  - Only Chromium is tested.
  - The 1,000-person performance checks haven't been run.
  - It isn't deployed anywhere.

## License

MIT, see [LICENSE](LICENSE). Third-party notices are in [NOTICE](NOTICE).
