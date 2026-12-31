# Threat model

Done at design time (day 1) against [ARCHITECTURE.md](ARCHITECTURE.md), and revisited whenever a decision changes. Method: list what's worth protecting, find where untrusted data crosses into the app, walk STRIDE over each crossing, then turn the mitigations into requirements that each have a test.

## What's worth protecting

| Asset | Why someone wants it | Harm if lost |
|-------|----------------------|--------------|
| Access inventory (who holds admin where, who has left but still has access) | It's a target list: the exact accounts to phish or take over | Confidentiality |
| Decisions, remediations, audit log | Changing them hides a missed removal or a self-approved grant | Integrity: the evidence is worthless if it can be edited |
| GitHub App private key | Read access to the organisation's members and teams (read-only by design, decision 4) | Confidentiality of org structure |
| Sessions and passwords | Act as an Admin | Everything above |
| Invitation links | Become a user with the invited role | Elevation |

## Trust boundaries

```mermaid
flowchart LR
    subgraph Untrusted
        BR[Browser and anything running in it]
        F[Uploaded CSV files]
        GHD[Data from GitHub: names, logins, team names]
    end
    subgraph App[Trusted: our containers]
        W[web]
        K[worker]
    end
    subgraph Data[Trusted, least privilege]
        DB[(PostgreSQL)]
        KEY[GitHub key file]
    end
    BR -- TB1: HTTPS, cookie --> W
    F -- TB2: upload --> W
    GHD -- TB3: API responses --> K
    W & K -- TB4: app DB role --> DB
    K -- reads --> KEY
    K -- TB5: SMTP, STARTTLS --> ML[Mail server and inboxes]
```

- **TB1, browser → web.** Every request is untrusted, including from signed-in users. Reviewers are insiders with a reason to keep their own access.
- **TB2, uploads.** CSV content is written by whoever made the export, and may include a hostile account name.
- **TB3, GitHub data.** Display names, team names and logins are chosen by GitHub users, so they're attacker-controlled text that ends up on screen and in exports.
- **TB4, app → database.** The app role is assumed to be compromisable (through SQL injection or a stolen connection string), so the database enforces what it can on its own.
- **TB5, worker → mail.** Only when mail is set up. Emails leave the app's control: they're forwarded, archived, and read by whoever has the inbox.

## STRIDE

| # | Threat | Where | Mitigation | Requirement |
|---|--------|-------|------------|-------------|
| S1 | Password guessing or credential stuffing on sign-in | TB1 | Lockout after 5 failures for 15 minutes, the same error for unknown email and wrong password, TOTP required for Admins, common-password list | SR1, SR2 |
| S2 | Stolen session cookie | TB1 | `HttpOnly`, `Secure`, `SameSite=Strict`, `__Host-` prefix, 30-minute idle and 8-hour absolute timeout, CSP to reduce XSS | SR3, SR9 |
| S3 | A reused or forwarded invitation link | TB1 | Single use, 72 hours, hashed at rest, bound to the invited email | SR4 |
| S4 | First-visitor-becomes-admin on a fresh install | Setup | No web setup. `bootstrap-admin` from the command line, only when there are no users | SR5 |
| S5 | A TOTP reset link taken over by someone else, or an Admin resetting a colleague to get in as them | TB1 | The link alone enrols nothing: it also needs the account's password. Single use, 24 hours, audited with the Admin who reset it. A newer reset revokes the older link | SR19 |
| S6 | Getting into someone's login through company sign-in: by claiming their email at the provider, forging or replaying its answer, or linking your own account from a browser they left open | TB1 | Identities are matched on the provider and its id for the person, never on email. The token's signature, issuer, audience, nonce and expiry are checked, with PKCE, and only the browser that started can finish. Linking needs the password and a code. **Residual:** whoever controls the provider can sign in as any linked user who has no authenticator app | SR23 |
| T1 | Changing decisions after close | TB4 | Service check plus a database trigger, and all changes logged | SR10 |
| T2 | Rewriting history in the audit log | TB4 | Hash chain, app role without UPDATE or DELETE, head hash in every evidence export. With `App:AnchorDirectory` set, the head hash is also saved outside the database each day and compared by the chain check. **Residual:** events since the last saved hash, and anyone who can also write to that folder | SR11, SR22 |
| T3 | Cross-site request forgery: a page on another site makes the browser submit a decision | TB1 | `SameSite=Strict` and an anti-forgery header required on every unsafe method | SR3 |
| T4 | A partial or tampered sync marking grants as removed, which would "verify" removals that never happened | TB3 | Only a successful, complete sync marks removals. Grants are matched on stable ids. Verification is never manual | SR13 |
| T5 | Lost update when two tabs decide the same item | TB1 | `If-Match` with the row version, 409 when stale | SR12 |
| R1 | "I never approved that" | TB1 | Every decision, reassignment, role change, import and close is an audit event with the actor, time and before/after, in the same transaction as the change | SR11 |
| I1 | A reviewer reads other teams' items or the full inventory | TB1 | Reviewer queries are filtered in SQL. Someone else's item returns 404. Evidence and inventory are Admin/Auditor only | SR6, SR7 |
| I2 | Secrets in logs or error responses | All | Problem details without stack traces, a list of fields never logged, a test that searches logs for planted secrets | SR15 |
| I3 | Hostile names turned into scripts in the UI (stored XSS) | TB2, TB3 | React escaping, no raw HTML rendering anywhere (ESLint rule), CSP `script-src 'self'` with no inline scripts | SR9 |
| I4 | Formula injection: a CSV cell becomes a formula in the auditor's spreadsheet | TB2, TB3 → export | Neutralise cells starting with `= + - @ \t \r` | SR14 |
| I5 | The GitHub key leaking | Worker | Read from a file, never logged, never in the database, never sent to the browser. The image doesn't contain it | SR15, SR16 |
| I6 | Reminder emails telling an outsider who has access to what | TB5 | They hold a due date and a link that needs sign-in: no names, systems, counts or campaign name. STARTTLS is required, and the worker refuses to send a password without it | SR20 |
| D1 | Huge or deeply broken uploads | TB2 | 5 MB request limit before parsing, 50,000 rows, 256 characters per field, streaming parse, import in the worker not the request | SR8 |
| D2 | Hitting GitHub rate limits takes syncs down | TB3 | Respect `Retry-After` and reset headers, cap pages per sync, back off between retries, fail the run cleanly | SR13 |
| D3 | Flooding job creation (sync spam) | TB1 | One running sync per system (409), Admin-only, rate limit on job-creating endpoints | SR8 |
| E1 | Reviewing your own access | TB1 | Checked at assignment, reassignment and decision, against the person behind the login. The link is by exact email, or set by another Admin (audited). A campaign can't start while a reviewer is neither linked nor marked as having no HR record, and items can't be moved to one. Remaining risk: an Admin who marks a login wrongly (audited, never their own login), and campaigns started before this rule | SR6 |
| E2 | An Admin promoting a user to Admin, or demoting the last Admin | TB1 | Role changes are Admin-only and audited. An Admin can't change their own role. The last active Admin can't be removed | SR7 |
| E3 | An endpoint added later without authorization | Code | The fallback policy requires sign-in. A test fails if any endpoint lacks an explicit policy | SR6 |
| E4 | SQL injection reaching DDL or the audit log | TB4 | EF Core parameters, raw SQL only through parameterised `FromSql`. The app role has no DDL and no UPDATE/DELETE on the audit log | SR10, SR11 |
| E5 | The GitHub App used to change the organisation | TB3 | Read-only permissions, checked by a test on the manifest | SR16 |
| E6 | One Admin bending a review alone, or making a second account to approve their own requests | TB1 | With `App:RequireApproval` on, a second Admin has to approve, for new Admins and Auditors too. With no second Admin the action is refused, so disabling the others gains nothing | SR21 |

## Security requirements

Each one has at least one automated test. The test names go in `TESTING.md` as they're written.

| Id | Requirement |
|----|-------------|
| SR1 | Sign-in lockout: 5 failures → 15-minute lockout. The same response and similar timing for unknown email, wrong password and locked account |
| SR2 | Passwords: at least 12 characters, rejected if in the common-password list, hashed with ASP.NET Core Identity's PBKDF2 (v3 format). Admins must have TOTP |
| SR3 | Session cookie flags and lifetimes as in decision 5. An anti-forgery header is required on POST, PUT, PATCH and DELETE |
| SR4 | Invitations: single use, expire after 72 hours, token stored as SHA-256 only, bound to the invited email |
| SR5 | No web setup path. `bootstrap-admin` refuses when any user exists |
| SR6 | Every endpoint has an explicit policy. Reviewers see only their own items (404 otherwise). Nobody reviews their own access |
| SR7 | Role changes: Admin only, never on yourself, never removing the last Admin. Disabling a user ends their sessions within 1 minute |
| SR8 | Uploads: 5 MB, 50,000 rows, 256 characters per field, UTF-8 only, all-or-nothing. Job-creating endpoints are rate-limited per user |
| SR9 | CSP `default-src 'self'; script-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'`. No raw HTML rendering in the frontend. HSTS outside development, also behind a TLS proxy listed in `App:TrustedProxies`, whose forwarded headers are the only ones believed (#12) |
| SR10 | A closed campaign's items can't change, enforced by a database trigger. The app role has no DDL rights |
| SR11 | The audit log covers every state change, written in the same transaction, hash-chained. The app role has INSERT and SELECT only. The verification command finds any edited or removed event |
| SR12 | Decisions use optimistic concurrency (`If-Match`). A stale write gets 409 |
| SR13 | Only a complete, successful sync can mark grants removed or verify remediations. Rate limits are respected |
| SR14 | Exports neutralise formula-leading cells. The evidence manifest has a SHA-256 per file and the audit head hash |
| SR15 | Secrets never appear in logs, problem details or API responses. Planted-secret log test |
| SR16 | The GitHub App asks only for read permissions. The private key is read from a file |
| SR17 | Containers run as non-root with a read-only filesystem, base images pinned by digest. CI runs Gitleaks, Semgrep, Trivy, and dependency audits (`dotnet list package --vulnerable`, `npm audit` for the web app) |
| SR18 | TOTP keys are sealed (AES-GCM) and recovery codes kept as HMACs, both bound to the user, with a key read from a file outside the database (#29). A user with TOTP on always gets the TOTP step, even if their key can't be read. The key can be replaced without re-enrolling (#188). Recovery codes are shown once, work once, and need a current authenticator code to replace. Making and using them is audited without the codes (#222) |
| SR19 | TOTP reset (#184): Admin only, never on yourself, audited, ends the user's sessions and deletes their key and recovery codes. The reset link is single use, valid 24 hours, hashed at rest, replaces any earlier one, and also needs the account's password, with wrong ones counting towards lockout. `reset-totp` on the server does the same when no Admin can sign in |
| SR20 | Reminder emails hold no review details. Mail is sent only to a server that offers STARTTLS, unless plaintext is allowed for a local mail catcher, and never plaintext with a password. The password is read from a file (#6) |
| SR21 | With `App:RequireApproval` on (#3), these need a second active Admin: closing with open items, any reassignment of items, inviting an Admin or Auditor, and a role change or re-enable that gives more access as one. Nobody approves their own request, which the database checks too. Every check runs again on approval. Requests expire after 7 days. The setting can't be changed in the app |
| SR22 | With `App:AnchorDirectory` set (#4), the worker saves the audit head once a day (UTC) and never replaces a saved one. The chain check fails if any saved hash is missing from the log or can't be read. The web app only reads the folder |
| SR23 | Company sign-in (#5): matched by issuer and subject only. Linking needs the password and, with TOTP on, a current code, and is dropped if the account changed meanwhile. A linked login can't use its password. TOTP is still asked for. Disabled and locked users stay out. Only another Admin can unlink. Linking and unlinking are audited. An invitation for a Member or Auditor can be accepted with a company account, checked again on the way back; an Admin's can't (#241). The client secret is read from a file |

## Known limits

- **A malicious Admin can do a lot unless `App:RequireApproval` is on.** Alone, they can reassign items to a friendly reviewer, close a campaign early, or invite a fake auditor. All of it is logged and shown in the evidence, but only the setting prevents it (SR21). It's off by default.
- **Two-person approval has gaps.** Two Admins who agree can still do anything. The approver has to know the invited person is real: the app can't check, and whoever holds the link can use it. Importing people, changing a system's owner, and choosing what goes into a campaign don't wait, and the first two affect who reviews what next time. Whoever runs the server can turn the setting off.
- **Free text in the audit log can't be erased.** Email fields are refused, but a reviewer who types a name or an email into a reason has put it there for good. The reason is the decision record, so it's kept as written.
- **The database owner can rewrite the audit chain consistently, and only a hash kept elsewhere shows it.** With `App:AnchorDirectory` set, one is saved a day and the chain check compares them all. What's left: events newer than the last saved hash can still be rewritten, someone who can also change the folder can hide it, and a deleted file is only noticed if it was the latest. Copying the files to write-once storage closes the last two. The app doesn't do that itself.
- **Read-only means slower removal.** A leaver's access stays until a human removes it. The app shows it as overdue, but can't fix it.
- **The data is only as good as the exports.** If the HR export says someone is active when they've left, the leaver hint won't fire.
- **A fake reminder looks like a real one.** Anyone can send an email that says "you have access to review" with their own link. The app can't stop that: SPF, DKIM and DMARC on the sending domain help, and so does reaching the app from a bookmark.
- **Company sign-in only protects the logins that use it.** It's off until configured, and each person has to link their account. Until then their password works, even after they're removed at the provider, so disable leavers here too. Someone already signed in stays in for up to 8 hours. Taking the `Sso` settings away brings every password back.
- **A set-up link for someone without a password is enough on its own.** They have no password to ask for, so whoever opens it first sets one, as with an invitation. While their company account is linked, that password signs nobody in, but it would once they're unlinked or the `Sso` settings go. The link works once, for 24 hours, and its use is in the audit log.
