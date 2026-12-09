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

Frontend type check, lint, unit tests and build run on the laptop and in CI with the same npm scripts. Playwright needs the compose stack, so it runs in CI. On Windows, run Vitest from an upper-case drive path (`D:\...`): with `d:\...` it loads twice and every test fails with "failed to find the current suite".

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
| SR1 | 5 wrong passwords → locked. The response body is the same for unknown email, wrong password and locked account |
| SR3 | Missing anti-forgery header → 400. Cookie flags as specified |
| SR7 | A disabled user's existing session gets 401 within the 1-minute stamp check (test sets the interval to zero) |
| SR15 | Planted secret values (password, invite token, GitHub key) never appear in captured logs or responses |
| SR16 | The manifest permission test passes |
| UI | Reviewer journey in Playwright: sign in, see only own items, keep with reason, revoke, bulk keep refused for flagged items. Zero serious or critical axe violations on every page. Usable at 375 px wide, keyboard only |

## Performance checks

Measured, not promised. Seeded synthetic org of 1,000 people across 5 systems (about 20,000 grants):

- the snapshot job finishes
- the reviewer item list returns a page of 50 in a reasonable time
- the evidence export for a closed campaign completes

The timings are recorded here with the machine and commit once measured. A test fails if the snapshot takes over 60 seconds, which only guards against an accidental quadratic loop. It isn't a benchmark.

## Test data

All data is synthetic. A seed generator (day 15) builds a made-up company with departments, managers, leavers, contractors, a few shared bot accounts, rare admin grants and dormant accounts. Each risk hint fires at least once, and a fixed random seed makes runs repeatable. GitHub fixtures are recorded from a throwaway test organisation and scrubbed of anything real before commit.

## Test report

CI uploads test results (TRX and the Playwright HTML report) as artifacts on every run. The README's test section links the latest run and states counts only from it.

## Results

Nothing yet: no code exists. Filled in from real runs as each day lands.
