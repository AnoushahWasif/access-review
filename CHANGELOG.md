# Changelog

## Unreleased

### Added
- Admins can see pending invitations on the Users page and revoke one. Accepting an invitation revokes any other pending one for the same email (#33).
- A Remediations page: owners mark their removals done, and Admins hand one to a new owner, with a recorded reason, when its owner was disabled or is missing (#103).
- An Admin can link a login to its HR record by employee ID on the Users page, or mark it as having none, for logins whose email differs from the HR file. Campaigns name the reviewers who have neither. An Admin can't set their own, and both actions are in the audit log (#91).
- An Admin can move all of a reviewer's open items to someone else at once, with one reason, from the campaign page. If any of them is about the new reviewer's own access, nothing moves (#102).
- The system page lists accounts with no person, so an Admin can link them there. Until now that needed the API. When a login fits exactly one name or email in the HR data, the app suggests that person, and the Admin confirms (#82).
- The key that seals authenticator keys can be replaced without anyone enrolling again. List the old key in `App:OldSecondFactorKeyPaths`, run `reseal-second-factor`, then remove it (#188).
- Setting up an authenticator app now ends with 10 recovery codes, shown once. The new account page (your email in the header) says how many are left and makes new ones, after a code from the app. Making and using them is in the audit log, without the codes. Until now sign-in accepted recovery codes, but the app never gave anyone any (#222).
- Reviewers with open items get an email when a campaign starts, 3 days before it's due and when it's overdue. It holds a due date and a link, nothing about the access. Off until the worker has a mail server (`Mail:Host`, see DEPLOYMENT.md). The local stack catches them in Mailpit, at http://localhost:8025. The campaign page shows who was last emailed, when and about what, and whose email can't be sent (#6).
- With `App:RequireApproval` on, closing a campaign with open items, moving items to another reviewer, and making someone an Admin or Auditor wait until a second Admin approves them on the new Approvals page. Off by default. The audit log and the evidence pack name both Admins (#3).
- The worker can save the audit log's latest hash to a folder once a day (`App:AnchorDirectory`), and the chain check compares the log with every saved one. That catches the database's owner rewriting the whole log or cutting its end off, which the chain alone can't show (#4).
- People can sign in through the company's identity provider, with any that speaks OpenID Connect. Off until the `Sso` settings are there. Each person links their company account once on their account page, and their password then stops signing them in. An authenticator code is still asked for. An Admin can unlink someone on the Users page (#5).
- Someone invited as a Member or Auditor can join with their company account, without choosing a password. If they need one later, an Admin sends them a set-up link from the Users page (#241).

### Changed
- A campaign can't start until every reviewer is linked to an HR record or marked as having none, and items can't be moved to someone who is neither. Until now it only warned. Campaigns already running carry on (#246).
- The web app is built with Vite 8, which needs Node 22.22.2 or later. The oldest browsers it is built for are now Chrome and Edge 111, Firefox 114 and Safari 16.4 (#129).

### Fixed
- A recovery code no longer signs in someone who was disabled or locked out after entering their password (#222).
- Closing a campaign with an open item about its own reviewer's access is now refused with a list of those items, not a server error (#91).
- Behind a proxy that ends TLS, HSTS is now sent and the sign-in rate limit counts each client, not the proxy. Forwarded headers are read only from the addresses in `App:TrustedProxies` (#12).
- Two Admins creating a system for the same GitHub installation at the same moment can no longer both succeed. A unique index decides, and the loser gets the usual 409. `migrate` stops, naming the installation, if a database already has two systems for one (#83).
- Exporting evidence no longer holds up every other write while it reads. The pack is read from a snapshot, and the export reads again if anything about the campaign changed meanwhile, so the files and the head hash still describe one moment (#112).
- A job that runs longer than its 5-minute lease keeps it: the worker renews it every minute, and stops the job if another worker has taken it. GitHub syncs can now wait up to 15 minutes for a rate limit, up from 3. Leases are set and checked by the database's clock, so a worker whose clock runs ahead no longer starts another worker's job (#55).
- `migrate` no longer waits forever when another run holds the migration lock (a hung migration, or a killed client whose session Postgres hasn't closed yet). It gives up after 2 minutes, or `Migrate__LockWaitSeconds`, with "Another migration is running" and exit code 1 (#20).

## 1.0.0 - 2026-12-17

The first release: the full review loop, from import to verified removal, with an evidence pack an auditor can check.

### What it does
- Imports people and managers from an HR CSV, and grants from a read-only GitHub App or a CSV per system. An upload that would remove more than 20% at once has to be confirmed.
- Campaigns freeze a snapshot of every grant in the chosen systems and give each grant to one reviewer: the person's manager, then the system owner, then an admin. Nobody reviews their own access.
- Risk hints with reasons (leaver, dormant, rare in their team, no owner, privileged, outside collaborator). Keeping a flagged or privileged grant needs a written reason.
- Closing a campaign turns open items into "not reviewed" and every revoke into a remediation, which the next sync verifies or reopens.
- A hash-chained audit log that pinpoints an edited, deleted or reordered event, and an evidence ZIP with a manifest of file hashes and the chain's head.
- Sign-in with Identity: passwords, TOTP (required for Admins), recovery codes, lockout and a rate limit. TOTP keys are sealed with a key file outside the database. Admins can reset a user's authenticator from the Users page, and `reset-totp` does it on the server when no Admin can sign in.
- Admins, Auditors and Members, checked on every endpoint by an access matrix test.

### Measured (CI, 17 Dec 2026)
- 593 .NET tests against a real PostgreSQL 18, 161 Vitest tests, 24 Playwright tests plus 6 screenshot captures.
- axe: no serious or critical findings on the 12 pages it checks.
- Trivy: no fixable HIGH or CRITICAL findings in either image, apart from one libc6 finding in Microsoft's base image, accepted until 24 Dec 2026.
- The synthetic seed (120 people, 317 grants across 5 systems) loads through the public API in about a minute.

### Known limits
- The second-factor key can't be rotated yet (#188).
- GitHub accounts are linked to people by hand, because the member API gives no email (#82).
- Open bugs: HSTS behind a TLS-terminating proxy (#12), logins linked by exact email only (#91), no way to revoke an invitation (#33), remediations with no active owner (#103), `migrate` waiting forever on the lock (#20), job leases not renewed (#55), a race creating two GitHub systems (#83), and the evidence export holding the audit lock (#112).
- Only Chromium is tested, the 1,000-person performance checks haven't been run, and it isn't deployed anywhere.
