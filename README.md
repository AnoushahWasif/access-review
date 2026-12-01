# access-review

Quarterly user access reviews for small teams. Pull who has access to what from GitHub and CSV exports, let each manager keep or revoke every grant, check on the next sync that revoked access is really gone, and give auditors an evidence pack they can verify.

**Status:** in progress (day 1: requirements, architecture and threat model, to be agreed before code). Nothing runs yet.

## Why

SOC 2 and ISO 27001 both ask for periodic access reviews. At a 20 to 200 person company this usually means exporting CSVs, emailing managers a spreadsheet, chasing replies and screenshotting the result. Reviews get rubber-stamped, and nobody checks that a "remove" was actually done. The commercial tools that fix this come bundled into compliance platforms priced for bigger companies.

## Planned

- Imports: GitHub organisation (read-only GitHub App), CSV for any other system, CSV of people and managers from HR
- Review campaigns with a frozen snapshot, one reviewer per item, no one reviewing their own access
- Risk hints with their reasons: leaver still active, account with no owner, dormant, admin, rare for the person's team
- Revocations tracked until a later sync shows the access is gone
- Hash-chained audit log and an evidence export for auditors

Stack: ASP.NET Core (.NET 10), PostgreSQL, React + TypeScript.

## License

MIT
