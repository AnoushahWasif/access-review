# Case study: access reviews that check their own results

## The problem

SOC 2 and ISO 27001 ask for periodic access reviews. In a small company that's a spreadsheet emailed to managers. Three things go wrong:

- **Rubber-stamping:** "keep all" takes one click.
- **Nobody checks the removal:** revoked access often stays, because no one looks at the system again.
- **Weak evidence:** screenshots, which an auditor can't verify.

I wanted a tool that makes the honest path the easy one. It should check its own outcome on the next sync, and hand the auditor something they can verify rather than trust.

## Constraints

- Built in 16 planned days, one plan-day at a time, each through issues, small pull requests and a review before merging.
- Security first: a written threat model (STRIDE) before any code, then a test for each security requirement.
- No real data anywhere. Everything is synthetic, down to the `example.test` addresses in the screenshots.
- .NET wasn't installed on my laptop, so every .NET build, test and image ran in CI. That forced CI to be the source of truth early.

## Decisions that mattered

1. **Rules that explain themselves, not a model.** Each risk hint carries its reason: "Left the company on 2026-11-30", "2 of 14 in Engineering have this". A reviewer can check a hint, and an auditor can see why an item was flagged. Keeping anything flagged needs a written reason.
2. **The database enforces what matters most.** Nobody can be assigned their own access, a closed campaign can't change, and the app role can't edit the audit log. These are constraints and triggers, so a bug or SQL injection in the app can't break them.
3. **Removals are verified, not trusted.** A revoke becomes a remediation. The next sync marks it verified when the grant is gone, or reopens it if someone clicked "done" too early.
4. **Evidence an auditor can check.** The audit log is a hash chain, so an edited or deleted event is caught at that event. The evidence ZIP's manifest records every file's hash and the chain's head. CSV cells that start like formulas are defused.
5. **One access matrix for every endpoint.** It covers every endpoint against seven kinds of caller, with the expected status code for each. A new endpoint without an entry fails the build.
6. **No back doors for convenience.** The demo data goes in through the public API, as an admin would do it, including the authenticator code. The laptop stack serves HTTPS rather than weakening the cookie rules for "local mode".

## What went wrong, and what caught it

| What happened | What caught it | The fix |
|---------------|----------------|---------|
| After signing in, the app still had "signed out" cached and sent people back to the sign-in page | CI, where the timing was slower than on the laptop | Fetch the session fresh after sign-in, plus a regression test that fails without the fix |
| Closing a campaign showed its result, then the message vanished | A component test that changed the campaign to closed, like the real server does | Keep the message on the page, not in the panel that disappears |
| A new ASP.NET Core advisory broke restore on every branch the morning it was published | NuGet audit with warnings as errors | Moved to the 10.0.16 security release the same day |
| Microsoft's base image had an unpatched libc CVE that I couldn't fix myself | Trivy in CI | Accepted with a written reason and a two-week expiry, and Dependabot now watches for the rebuilt image |
| Auditors could end up deciding items if they manage someone in the HR data | Reading the server while building the auditor's screens | Filed ([#101](https://github.com/AnoushahWasif/access-review/issues/101)). It's a server change, and the UI hiding a button wouldn't be a fix |
| Dates wrapped mid-number on a phone | Looking at the screenshots CI took for this README | One CSS class |

## Results

From CI on `main`, 10 Dec 2026:
- 511 .NET tests against a real PostgreSQL, 128 Vitest tests, and 22 Playwright tests.
- axe: no serious or critical accessibility findings on 10 pages.
- Trivy: no fixable HIGH or CRITICAL findings, apart from the one accepted until 24 Dec.
- Docker: both images are chiseled and run as non-root.

The synthetic company (120 people, 317 grants across 5 systems) seeds through the API in about a minute. Details are in [TESTING.md](TESTING.md#results) and [TEST_REPORT.md](TEST_REPORT.md).

## What's next

- **Pages:** an accept-invitation page and a users page ([#158](https://github.com/AnoushahWasif/access-review/issues/158)).
- **Auditors as reviewers:** the server fix ([#101](https://github.com/AnoushahWasif/access-review/issues/101)).
- **Open decisions:** how much personal data the audit log may keep ([#52](https://github.com/AnoushahWasif/access-review/issues/52)), and whose email the evidence should show ([#113](https://github.com/AnoushahWasif/access-review/issues/113)).
- **TOTP hardening:** encrypt the keys at rest, and refuse a reused code ([#29](https://github.com/AnoushahWasif/access-review/issues/29), [#31](https://github.com/AnoushahWasif/access-review/issues/31)).
- **Performance:** measure it at 1,000 people.
- **Deployment:** a hosted demo, once a deployment option is approved ([DEPLOYMENT.md](DEPLOYMENT.md)).
