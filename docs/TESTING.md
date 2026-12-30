# Testing

How the app is tested, and what "done" means for each feature. Numbers in the results section are filled in only from real runs, and each comes with the commit it was measured on.

## Layers

| Layer | Tool | Proves | Runs |
|-------|------|--------|------|
| Unit | xUnit v3 | Pure rules: risk hints, reviewer assignment order, CSV row validation, export cell neutralising, hash-chain computation, retry backoff | Laptop and CI |
| Integration | xUnit v3 + `WebApplicationFactory` + Testcontainers (PostgreSQL 18) | Real HTTP through the real middleware into a real database: authorization, CSRF, concurrency, triggers, database role permissions, jobs, imports, syncs against recorded GitHub responses | Laptop (needs Docker) and CI |
| Frontend unit | Vitest + Testing Library | Components: decision form rules (reason required), error and empty states, the 409 conflict message | Laptop and CI |
| End-to-end | Playwright + axe-core | Whole journeys in a real browser against the compose stack, plus automatic accessibility checks on every page | CI only |
| Static and supply chain | Roslyn analyzers (warnings as errors), ESLint, Semgrep, Gitleaks, Trivy, `dotnet list package --vulnerable`, `npm audit` | Code smells, known-bad patterns, leaked secrets, vulnerable images and packages | CI (Gitleaks and analyzers locally too) |

Frontend type check, lint, unit tests and build run on the laptop and in CI with the same npm scripts. Playwright needs the compose stack, so it runs in CI. It can run locally too, with Docker:

```bash
scripts/dev-cert.sh                      # once: the localhost certificate in .certs/
cp .env.example .env                     # then fill in the three passwords
docker compose up -d --build
cd web && npx playwright install chromium
NODE_EXTRA_CA_CERTS=../.certs/localhost.crt npx playwright test
```

Playwright's global setup seeds the empty install (decision 20), so it needs a fresh stack each run: `docker compose down --volumes` first. To look around a seeded stack by hand, run `bootstrap-admin` and pass its link to the seed instead:

```bash
docker compose run --rm web bootstrap-admin --email admin@example.test
cd web && SEED_PASSWORD='<12+ characters>' NODE_EXTRA_CA_CERTS=../.certs/localhost.crt npm run seed -- --setup-link '<link>' --campaign
```

The seed prints the admin's TOTP key to add to an authenticator app. `npm run seed -- --out dir` only writes the CSV files, for uploading through the pages. On Windows, run Vitest from an upper-case drive path (`D:\...`): with `d:\...` it loads twice and every test fails with "failed to find the current suite".

There are no mocks for the database or for our own code. The only fake is GitHub, replaced by recorded responses (decision 16), because tests must not depend on a live organisation or its rate limits.

## The access matrix

The biggest risk in this app is someone seeing or changing what they shouldn't, so authorization gets its own test.

1. **Inventory test.** It lists every endpoint from ASP.NET Core's endpoint data source and fails if any endpoint has no explicit policy, or if it isn't in the matrix below. Adding an endpoint without deciding who may call it breaks the build.
2. **Matrix test.** One table: endpoint × caller → expected status. The callers are:
   - anonymous
   - Admin
   - Auditor
   - the assigned reviewer
   - another reviewer
   - a reviewer whose own access is the item
   - a disabled user

   Each cell is one request against seeded data. A row is a single line of test data, so the full matrix stays readable in one file.
3. **Leak checks.** For list endpoints, the response for "another reviewer" must not contain any id from the seeded items that belong to someone else, not just the right status code.

## Acceptance checks

A feature is done when its checks pass in CI. Story ids are from [REQUIREMENTS.md](REQUIREMENTS.md), and SR ids from [THREAT_MODEL.md](THREAT_MODEL.md).

| Area | Check |
|------|-------|
| S1, SR5 | `bootstrap-admin` twice: second run exits non-zero, user count stays 1 |
| S3 | People import with a manager loop, unknown manager, bad encoding, 50,001 rows, a 300-character name: each rejected or capped as specified, nothing written |
| S3 | An import that would mark more than 20% of active people as left is refused without the confirm flag |
| S4, SR13 | Sync from recorded responses: counts match the fixture. A login rename keeps the account id. A sync that fails on page 3 changes no grants |
| C1 | On the seeded org, item count = grant count in scope. No item has its own person as reviewer. A stale system blocks creation and is named |
| C2, SR6 | Matrix test passes. Bulk keep with one flagged item → 422 and no items changed |
| SR12 | Two decisions with the same `If-Match`: one 200, one 409, the final decision is the first one |
| C5, SR10 | Close creates exactly one remediation per revoke, also under two concurrent close requests. Closing with undecided items marks them `not_reviewed`. A raw `UPDATE` on a closed item fails at the database |
| R2 | Revoke → mark done → sync with the grant still present → back to open, `times_reopened = 1` → sync without it → verified with that sync's id. The same sequence for a CSV system using uploads |
| R3, SR14 | Evidence ZIP: manifest hashes match the files. A login `=HYPERLINK("x")` is exported as `'=HYPERLINK("x")`. Reviewer pace shows 30 decisions in one minute for a seeded reviewer who made them that fast |
| R4, SR11 | Editing, deleting or reordering any event is detected at that event. 50 concurrent writers produce a valid chain. The app role's `UPDATE` on `audit_events` is refused |
| SR22 | The database owner rewrites every hash consistently, or cuts off the end: the chain check alone passes, and the comparison with the saved hashes fails. Damaged files are reported. In CI the worker saves one and the browser test reads it back |
| SR23 | Against a stand-in provider: a token with the wrong signature, issuer, audience, nonce or expiry, a callback opened in another browser or used twice, the right email with an identity nobody linked, and disabled or locked users all stay out. A linked user's password stops working, and works again after an Admin unlinks them. Joining from an invitation: revoked or used during the trip, a company account already in use, two trips at once, an Admin's invitation, and every way someone without a password gets one |
| SR1 | 5 wrong passwords → locked. The response body is the same for unknown email, wrong password and locked account |
| SR3 | Missing anti-forgery header → 400. Cookie flags as specified |
| SR7 | A disabled user's existing session gets 401 within the 1-minute stamp check (test sets the interval to zero) |
| SR15 | Planted secret values (password, invite token, GitHub key) never appear in captured logs or responses |
| SR16 | The manifest permission test passes |
| C4, SR20 | Over a simulated month each reminder goes out once, on its day. No email holds a login, name, system or campaign name. A mail server without STARTTLS gets nothing |
| A1, SR21 | With approval on, each covered action changes nothing until another Admin approves. The Admin who asked can't approve it, in the app or by SQL. Disabling the other Admins, or promoting a disabled user first, doesn't get around it. The browser tests run with it off |
| UI | Reviewer journey in Playwright: sign in, see only own items, keep with reason, revoke, bulk keep refused for flagged items. Zero serious or critical axe violations on every page. Usable at 375 px wide, keyboard only |

## Performance checks

Measured, not promised. Seeded synthetic org of 1,000 people across 5 systems (about 20,000 grants):

- the snapshot job finishes
- the reviewer item list returns a page of 50 in a reasonable time
- the evidence export for a closed campaign completes

The timings are recorded here with the machine and commit once measured. A test fails if the snapshot takes over 60 seconds, which only guards against an accidental quadratic loop. It isn't a benchmark.

## Test data

All data is synthetic. `web/seed/generate.ts` builds a made-up company, the same one for the same seed:
- **People:** a CEO and six departments with heads, about 6% contractors, and about 5% recent leavers.
- **Five CSV systems** (AWS, Okta, Salesforce, Jira, Payroll), with owners. They include rare admin grants, a deploy bot with no email, a partner integration nobody in HR owns, dormant and never-used accounts, and a login that is a spreadsheet formula (for the evidence export).
- **Addresses:** every one is under `example.test`.

Every risk hint a CSV system can give fires at least once, and a unit test checks that. `outside_collaborator` comes only from GitHub, so the recorded GitHub fixtures cover it. Those fixtures are recorded from a throwaway test organisation and scrubbed of anything real before commit.

## Test report

CI uploads test results (TRX and the Playwright HTML report) as artifacts on every run. The README's test section links the latest run and states counts only from it.

## Results

From CI on 17 Dec 2026, the run for #193 (the authenticator reset in the web app):

| Suite | Result |
|-------|--------|
| .NET (unit and integration, real PostgreSQL 18) | 593 passed, 0 failed |
| Vitest (components, API client, seed generator and loader) | 161 passed |
| Playwright, Chromium | 24 passed, plus 6 screenshot captures, in 2.3 minutes: the setup sign-ins (including an admin with TOTP), the reviewer journey, admin and auditor views, 375 px with the keyboard alone, and invite → accept with TOTP → sign in → authenticator reset → enrol a new app → sign in |
| axe (WCAG 2.0/2.1 A and AA) | No serious or critical findings on the 12 pages checked: sign-in, my reviews, not found, systems, a system, people, campaigns (as admin and as auditor), a campaign, the audit log, users, and the accept page with its QR code. Moderate and minor findings aren't gated or reported |
| Trivy | 0 fixable HIGH or CRITICAL in either image, with one libc6 finding accepted until 24 Dec 2026 (`.trivyignore`) |

The seed used in those runs (120 people) loaded through the API with these results:
- **Grants:** 317 across the five systems: AWS 62, Okta 123, Salesforce 44, Jira 63, Payroll 25.
- **Accounts linked to people by email:** AWS 57 of 59, Okta 120 of 121, Salesforce 42 of 43, Jira 62 of 62, Payroll 25 of 25. The ones not linked are the bots and the partner integration, on purpose.
- **Campaign:** the snapshot and activation succeeded.

Not measured yet: the performance checks above (1,000 people), Firefox and WebKit, and screen readers beyond what axe checks.
