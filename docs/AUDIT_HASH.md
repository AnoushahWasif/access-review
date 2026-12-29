# Checking the audit hash chain offline

Every audit event carries the hash of the event before it (decision 9). An evidence pack's `audit-events.jsonl` has each event's `prevHash` and `hash`, so an auditor can recompute them without the app or its database. This page is the exact input. `AuditHash` in `src/AccessReview.Core/Audit/AuditHash.cs` is the code. `AuditHashDocTests` checks the example below against that code, so if the code changes without this page, the build fails.

## The quick way

```sh
python -I scripts/verify_evidence.py evidence-<campaign id>.zip
```

Standard library only, Python 3.12. It checks:

- every file against the SHA-256 and size in `manifest.json`, and that no file was added or left out
- every event's hash, recomputed from its own fields and its `prevHash`
- that each event's `prevHash` is the previous event's hash, where the two events have consecutive `seq` numbers
- that the manifest's `auditHead` is the last event in the file (the export's own event)

Exit code 0 means everything matched, 1 means it found problems and printed each one, and 2 means the file couldn't be read as an evidence pack.

## The formula

```
hash = SHA-256( prevHash bytes (32) || canonical event bytes (UTF-8) )
```

The first event in the database has a `prevHash` of 32 zero bytes. In the pack, `prevHash` and `hash` are lower-case hex.

## The canonical event

It's one JSON object with no whitespace and exactly these seven keys, in this order:

| Key in the hash | From the `audit-events.jsonl` field | Form |
|---|---|---|
| `action` | `action` | string |
| `actor` | `actorUserId` | lower-case GUID with hyphens, or `null` |
| `at` | `at` | UTC, exactly six decimal places: `2026-12-04T09:30:15.123456Z` |
| `data` | `data` | the canonical data object (below) |
| `id` | `id` | lower-case GUID with hyphens |
| `target_id` | `targetId` | lower-case GUID with hyphens, or `null` |
| `target_type` | `targetType` | string |

`seq` and `hash` aren't part of the input.

### The data object

Postgres stores `data` as jsonb, which reorders keys and adds spaces. The pack has it as Postgres returns it, so it has to be rewritten before hashing:

- Object keys are sorted by UTF-16 code unit, the way .NET's ordinal comparison works. This is the same as code-point order except when a key has a character above U+FFFF, such as an emoji. Those sort as surrogate pairs (`D800`-`DFFF`), which come before `E000`-`FFFF`.
- There are no spaces or newlines anywhere. Arrays keep their order.
- Numbers are whole numbers in the signed 64-bit range, written plainly (`-0` is written `0`). The app refuses decimals and exponents when it writes an event, so they never appear.
- Nesting is at most 64 levels. There are no duplicate keys and no null characters; the app refuses both.

### Strings

Strings are escaped the way .NET's `System.Text.Json` escapes them by default. That's stricter than plain JSON:

| Character | Written as |
|---|---|
| `"` | `\u0022` |
| `\` | `\\` |
| backspace, tab, newline, form feed, carriage return | `\b` `\t` `\n` `\f` `\r` |
| `&` `'` `+` `<` `>` `` ` `` | `\u0026` `\u0027` `\u002B` `\u003C` `\u003E` `\u0060` |
| other control characters, and DEL (U+007F) | `\u00XX` |
| anything outside ASCII | `\uXXXX`, upper-case hex; characters above U+FFFF as two surrogates (`🔒` is `\uD83D\uDD12`) |
| every other printable ASCII character | itself |

## Worked example

One line of `audit-events.jsonl`:

```json
{"seq":4812,"id":"0193a1f2-5c3e-7d41-8b2a-6f0e9c1d2a3b","at":"2026-12-04T09:30:15.123456Z","actorUserId":"01937a6e-0000-7000-8000-000000000001","action":"campaign_item.reassigned","targetType":"campaign_item","targetId":"0193a1f2-0000-7000-8000-00000000a001","data":{"to": "01937a6e-0000-7000-8000-000000000003", "from": "01937a6e-0000-7000-8000-000000000002", "reason": "Zoë's team <payments> + on-call & leads"},"prevHash":"9f2c4e1a7b3d5f6081a2c3e4f5061728394a5b6c7d8e9f0a1b2c3d4e5f607182","hash":"f161c36adc7386e2e8e9157f6dd2623ad61457830219bfb9b01f286ddfab0009"}
```

The canonical event. The data keys are now sorted, and `ë ' < > + &` are escaped:

```
{"action":"campaign_item.reassigned","actor":"01937a6e-0000-7000-8000-000000000001","at":"2026-12-04T09:30:15.123456Z","data":{"from":"01937a6e-0000-7000-8000-000000000002","reason":"Zo\u00EB\u0027s team \u003Cpayments\u003E \u002B on-call \u0026 leads","to":"01937a6e-0000-7000-8000-000000000003"},"id":"0193a1f2-5c3e-7d41-8b2a-6f0e9c1d2a3b","target_id":"0193a1f2-0000-7000-8000-00000000a001","target_type":"campaign_item"}
```

SHA-256 of the 32 `prevHash` bytes followed by those UTF-8 bytes:

```
f161c36adc7386e2e8e9157f6dd2623ad61457830219bfb9b01f286ddfab0009
```

## What this does and doesn't prove

- A pack holds only one campaign's events, so `seq` has gaps where other campaigns' events sat. Across a gap, the link can't be checked from the pack alone. Only consecutive events are linked here.
- A matching chain shows the events weren't edited after they were hashed. It doesn't show the database wasn't rewritten as a whole: someone with the database owner role can recompute every hash. That's why the manifest records the head hash at export time. Comparing that head with a later chain check, or with a hash saved outside the database, catches a rewrite.

## Hashes saved outside the database

With `App:AnchorDirectory` set, the worker saves the log's latest hash once a day (UTC) as `audit-head-YYYY-MM-DD.json`:

```json
{"seq":4812,"hash":"f161c36adc7386e2e8e9157f6dd2623ad61457830219bfb9b01f286ddfab0009","at":"2026-12-29T00:00:41.120394+00:00"}
```

"Check the chain" compares the log with every file. By hand, the event with that `seq` must have that `hash`, in the database or in any evidence pack that includes it. If the chain is whole and the hash matches, nothing up to that event has changed since the file was saved.
