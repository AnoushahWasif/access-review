# Requirements

Written before any code. Each story has acceptance criteria that a test can check; `TESTING.md` says which kind of test.

## The problem

A company with 20 to 200 people uses GitHub plus a handful of SaaS tools. Its SOC 2 or ISO 27001 auditor asks, once a quarter, for proof that someone looked at every person's access and removed what wasn't needed (SOC 2 CC6.2 / CC6.3, ISO 27001:2022 control 5.18).

What happens today:
1. The security or IT lead exports member lists from each tool into a spreadsheet.
2. They email each manager the rows for their team and chase replies for two weeks.
3. Managers reply "all fine" to 200 rows in 30 seconds.
4. "Remove" answers go into a ticket queue, and nobody checks they were done.
5. The evidence is a folder of screenshots and a spreadsheet anyone could have edited.

What the auditor actually wants: a complete list as of a date, a named person's decision on each line, removals that really happened, and records that can't be quietly changed afterwards.

## Users

| Role | Who | Can |
|------|-----|-----|
| Admin | Security / IT lead (1 to 3 people) | Connect systems, import people, invite users, create and close campaigns, reassign items, see everything |
| Reviewer | Managers and system owners. Any signed-in member assigned an item | See and decide only the items assigned to them |
| Auditor | External or internal auditor | Read campaigns, decisions, remediations, audit log and evidence. Change nothing |

Roles belong to the app login, not to the person being reviewed. One login can be an Admin and also a person whose access is under review.

## Words used in these docs

- **Person**: an employee or contractor, from the HR import. Has a manager, a department, a status (active or left) and an end date.
- **System**: a place where access exists: a GitHub organisation, or anything exported to CSV (AWS IAM, Google Workspace, Slack, the CRM).
- **Account**: one login in one system (`octocat` in the GitHub org). Linked to a person, or "unlinked" if no person matches.
- **Entitlement**: something an account can hold in a system: `org:admin`, `team:platform`, `outside-collaborator`, `role:billing-admin`.
- **Grant**: one account holding one entitlement. This is the unit being reviewed.
- **Campaign**: one review round. Freezes a copy of all grants in scope and assigns each one to a reviewer.
- **Item**: one grant inside a campaign, with its reviewer and decision.
- **Remediation**: the follow-up for a "revoke" decision, closed only when a later sync shows the grant gone.

## User stories

### Setup

**S1. First admin.** As the person installing the app, I create the first Admin from the command line, so the web app never has a "first visitor becomes admin" moment on the internet.
- `bootstrap-admin --email x` works only when there are no users yet. Run again while its setup link is still valid, or once anyone has an account, it exits non-zero and changes nothing.
- If the setup link expires unused, running it again issues a new one. Otherwise a lost link would lock the owner out of their own install.
- It prints a one-time setup link valid for 24 hours. The token is after a `#`, so browsers never send it to the server or put it in logs. The link sets a password, and the account isn't created until an authenticator app is enrolled and a code from it checks out.

**S2. Invite users.** As an Admin, I invite a reviewer or auditor by email and role.
- The invite link is single use, expires after 72 hours, and only a hash of its token is stored.
- Accepting it with a password under 12 characters, or one found in the built-in common-password list, fails with a message saying which rule was broken.
- Admins can't finish sign-in without TOTP. Reviewers and auditors can turn it on. (Passkeys are later.)
- Setting up an authenticator app shows 10 recovery codes once. Each signs in once in place of the app. A signed-in user can see how many are left and replace them, after a code from the app.

**S3. Import people.** As an Admin, I upload the HR export (`people.csv`: employee id, email, name, department, manager's employee id, status, end date).
- The import is all or nothing: one bad row rejects the file with a list of every problem (row number, column, reason), up to 100.
- Manager loops (A manages B manages A) and unknown manager ids are rejected.
- People missing from a new import are marked "left" with today's date, not deleted. A file that would mark more than 20% of active people as left needs a confirm flag, because that is more likely a truncated export than a layoff.

**S4. Connect GitHub.** As an Admin, I install the app's GitHub App on our organisation with read-only permissions.
- A sync records org owners and members, outside collaborators, team memberships, and each account's stable numeric id.
- A login rename on GitHub doesn't create a new account, because accounts are matched on the numeric id.
- The app never requests write permission. A test checks the permission set in the app manifest.

**S5. Import a CSV system.** As an Admin, I create a system (say "AWS IAM") and upload its export (`account_id, login, email, entitlement, privileged, last_login`).
- One row per grant. Duplicate rows count once and are reported.
- Same validation rules and all-or-nothing behaviour as S3.
- Each upload is a sync run of that system. Grants missing from the file are marked removed, exactly like a GitHub sync, so the staleness rule (C1) and removal checks (R2) work the same for CSV systems. A file that would remove more than 20% of the system's grants needs the confirm flag (same reason as S3).

**S6. Link accounts to people.** Accounts link to people automatically by exact email match (case-insensitive). An Admin can link or unlink by hand, and manual links survive later syncs.
- Accounts with no link show up as "unlinked", and so do accounts whose email matches two people.
- For an unlinked account, the app suggests a person when its login fits exactly one name or email. It never links on that alone, because people choose their own logins.

### Campaigns

**C1. Create a campaign.** As an Admin, I pick systems, a due date and a name. The app takes a snapshot and proposes reviewers.
- The snapshot needs the latest sync of every chosen system to have succeeded within the last 7 days. Otherwise creation is refused and the stale systems are named.
- Every grant in scope becomes one item. Item count equals grant count at that moment (checked by a test on seeded data).
- Reviewer rule, in order: the person's manager → the system owner → any Admin who isn't the person. The reviewer is never the person whose access it is.
- If an item still has no valid reviewer (a two-person company where the admin is the only manager), creation fails and lists those items.
- The campaign starts as a draft. Items and reviewers can be checked and reassigned before activation.
- It can't be activated while a reviewer is disabled, or while a reviewer's login is neither linked to an HR record nor marked as having none. Without that, the app couldn't tell when a grant is the reviewer's own.

**C2. Review my items.** As a Reviewer, I see only the items assigned to me, grouped by person, with risk hints and their reasons.
- Asking for another reviewer's item by id returns 404 (not 403), so ids can't be probed.
- I can decide while the campaign is active and change my mind until it closes. Every change is in the audit log.
- "Keep" needs a written reason when the item is privileged or has any risk hint.
- "Revoke" doesn't need a reason.
- Bulk "keep" is allowed only for items with no risk hint and not privileged. The server checks this too: a bulk request that includes a flagged item fails whole.
- If two tabs decide the same item, the second one gets 409 and sees the current decision.

**C3. Reassign.** As an Admin, I move items to another reviewer (a manager left mid-campaign). The rule against reviewing your own access is checked again, and items can't go to someone whose login is neither linked to an HR record nor marked as having none. I can move one item, or everything a reviewer hasn't decided at once.

**C4. Track progress.** As an Admin, I see progress per reviewer (decided, open, overdue) and per system. If a mail server is set up, reviewers with open items get an email when the campaign starts, 3 days before it's due, and when it's overdue. Each goes out once and holds only a due date and a link.

**C5. Close a campaign.** As an Admin, I close the campaign once all items are decided, or earlier with a written reason. In that case the open items are recorded as "not reviewed", never as kept.
- After closing, decisions, reviewers and items can't change. The database rejects updates to items of a closed campaign. That isn't only a UI rule.
- Every revoke decision becomes a remediation assigned to the system owner, due 14 days after close.

### Approvals

**A1. Get a second Admin to agree.** As the organisation, I can require two Admins for actions one could misuse (`App:RequireApproval`, off by default).
- These wait: closing with open items, moving items to another reviewer (drafts too), inviting an Admin or Auditor, and a role change or re-enable that gives someone more access as an Admin or Auditor.
- Closing a finished campaign, inviting a member, and disabling or demoting someone don't wait. Shutting out a stolen account has to be quick.
- Nothing changes until another Admin approves. Then the action runs with all its usual checks. If it no longer fits (the item moved, the campaign closed), nothing changes and the approver is told why.
- I can't approve my own request, but I can withdraw it. A request runs out after 7 days, and only one can be open for the same thing.
- With no other active Admin, the action is refused.
- An approved invitation's link is shown to the approver, not to whoever asked.
- The audit log and evidence name both Admins, and rejected requests about a campaign are in its evidence.

### After the review

**R1. Do the removal.** As a system owner, I remove the access in the real system, then mark the remediation "done".
- The app never removes access itself (decision 4 in `ARCHITECTURE.md`).

**R2. Verify the removal.** On every successful sync (GitHub fetch or CSV upload) of the system, the app checks the grant again for each open or done remediation.
- Grant gone → "verified", with the sync run that proved it.
- Grant still there → back to "open", and the remediation records that it was marked done but wasn't.
- A remediation can't be verified by hand. Only a sync can verify it.
- If the grant disappears before anyone marks it done, it's still verified. The removal happened, which is what counts.

**R3. Evidence.** As an Auditor or Admin, I download one closed campaign's evidence as a ZIP:
- items and decisions (CSV)
- remediations with their verification sync (CSV)
- the campaign's audit events (JSON Lines)
- reviewer pace (CSV): per reviewer, the number of decisions, the shortest gap between two decisions, and the most decisions in any one minute
- reassignments and early-close reasons, listed on their own
- a summary (Markdown)
- `manifest.json` with the SHA-256 of every file plus the audit-chain head hash at export time

People are shown by their email at export time, each with a user id column next to it (`reviewer_id`, `decided_by_id`, `owner_id`, and so on). The id is what the audit events use and it never changes, so a row can be matched to its events even if an email does.

Any cell starting with `=`, `+`, `-`, `@`, tab or carriage return is prefixed with `'`, so a hostile account name can't become a spreadsheet formula.

**R4. Verify the audit log.** As an Auditor, I run a check that recomputes the hash chain. It reports the first broken event, or "intact up to event N, head hash H".

### Risk hints (shown to reviewers, never decide anything)

| Hint | Fires when | Notes |
|------|------------|-------|
| Leaver | Linked person has status "left", or an end date in the past | The main reason access reviews exist |
| Unlinked | Account has no person | Shared accounts, bots, or someone nobody knows |
| Dormant | `last_login` older than 90 days | Only for systems that provide it. GitHub's member API doesn't, so GitHub grants never get this hint |
| Privileged | Entitlement marked privileged (GitHub org owner, CSV `privileged=true`) | |
| Outside collaborator | GitHub outside collaborator | |
| Rare for team | Fewer than 20% of the person's department hold this entitlement, and the department has at least 5 people | Shown as a count: "2 of 14 in Engineering have this" |

## Edge cases

- A person who manages themselves in the HR data. Rejected at import.
- A person who leaves mid-campaign. Their items keep the snapshot status, and the next campaign picks it up. The reviewer sees the status as of the snapshot, with a date.
- A reviewer who leaves mid-campaign. Their login is disabled, and their open items show on the Admin's "needs reassigning" list.
- An account linked to a person who appears twice in GitHub (two logins). Both become items for the same reviewer.
- A grant removed between snapshot and decision. The item stays, because it was true at snapshot time. A revoke on it verifies at the next sync.
- Empty campaign (no grants in scope). Refused.
- A campaign whose due date has passed. It stays active, items show as overdue, and nothing auto-closes.
- Unicode in names, right-to-left text, very long names (cut at 256 characters on import, with a warning).
- A CSV with a byte-order mark, Windows line endings, quoted commas or a trailing empty line. All accepted.
- A CSV in another encoding (not valid UTF-8). Rejected with that reason.
- Times: everything is stored in UTC. Due dates are calendar dates in the org's configured time zone (`App:TimeZone`, an IANA id; UTC when unset).

## Failure scenarios

| What fails | What the user sees | What must stay true |
|------------|--------------------|---------------------|
| GitHub returns errors or rate-limits halfway through a sync | The sync run shows "failed" with the reason. The previous successful sync stays current | A half-finished sync never becomes the snapshot source, and never marks grants as removed |
| Worker crashes mid-job | The job is picked up again after its lease expires (5 minutes) | Jobs are written so running one twice gives the same result |
| Database unavailable | API returns 503. `/health/ready` fails. Nothing is cached in the browser as if it were saved | No decision is ever reported as saved before the transaction commits |
| GitHub App key wrong or revoked | Sync fails with "authentication to GitHub failed". The key never appears in logs | |
| Uploaded file too big or malformed | 413 or 422 with reasons. Nothing imported | |
| Two Admins close the same campaign at once | One succeeds, the other gets 409 | Exactly one set of remediations |

## Abuse cases

People who will try to get around the process, not just attackers from outside:

- **The rubber-stamper.** A manager clicks "keep" on everything. Bulk keep is blocked for flagged items, reasons are required, and the evidence shows decisions per minute for each reviewer, so an auditor can spot 200 decisions in 40 seconds.
- **Keeping your own admin.** A user tries to review their own grants directly, by reassignment, or by being linked to someone else. The check runs at assignment and again at decision time, against the person behind the login.
- **The quiet edit.** An Admin changes a decision after close to cover a missed revoke. Closed items are blocked by the database, and every write is in the hash-chained log.
- **Admin colluding with a reviewer.** An Admin reassigns their own items to a friendly reviewer. Possible by design (someone has to reassign), but every reassignment is logged with who and why, and the evidence pack lists reassignments separately. Stated as a known limit in the threat model.
- **The curious reviewer.** A manager tries other teams' item ids, campaign ids or the export URL. Returns 404 or 403, covered by the access matrix tests.
- **The hostile data.** A GitHub display name or CSV cell holding `<script>`, `=HYPERLINK(...)`, or 10 MB of text. React escapes output, a strict CSP blocks inline scripts, export cells are neutralised, and field lengths are capped on import.

## Out of scope for v1

- Removing access automatically (decision 4 in `ARCHITECTURE.md`).
- SSO / OIDC sign-in. Added after v1, off by default ([#5](https://github.com/AnoushahWasif/access-review/issues/5)).
- Email about anything other than open reviews: invitation links, removals and failed syncs stay on screen.
- More than one organisation per install. Each company runs its own copy (decision 1 in `ARCHITECTURE.md`).
- Connectors other than GitHub and CSV.
- A mobile app. The web UI must work on a phone-width screen.
