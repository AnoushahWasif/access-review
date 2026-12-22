"""Tests for verify_evidence.py. Standard library only:

python -I -m unittest discover -s scripts
"""

import contextlib
import hashlib
import io
import json
import tempfile
import unittest
import warnings
import zipfile
from pathlib import Path
from unittest import mock

import verify_evidence as v

ZERO = "0" * 64
ACTOR = "01937a6e-0000-7000-8000-000000000001"
CAMPAIGN = "01937a6e-0000-7000-8000-0000000000c1"


def event(seq: int, prev: str, data: str = '{"role": "auditor"}', **fields: object) -> dict[str, object]:
    """One audit-events.jsonl line with a correct hash. data is raw JSON, as jsonb hands it back."""
    line: dict[str, object] = {
        "seq": seq,
        "id": f"01937a6e-6b8c-7c2f-9a41-{seq:012x}",
        "at": "2026-12-04T09:30:15.123456Z",
        "actorUserId": ACTOR,
        "action": "campaign_item.decided",
        "targetType": "campaign",
        "targetId": CAMPAIGN,
        "data": json.loads(data),
        "prevHash": prev,
    }
    line.update(fields)
    line["hash"] = v.event_hash(line)
    return line


def chain(*seqs: int) -> list[dict[str, object]]:
    """Events with these seq numbers; consecutive ones are linked, others get an unrelated prevHash."""
    lines: list[dict[str, object]] = []
    for seq in seqs:
        if lines and lines[-1]["seq"] == seq - 1:
            prev = str(lines[-1]["hash"])
        else:
            prev = hashlib.sha256(str(seq).encode()).hexdigest()
        lines.append(event(seq, prev))
    return lines


def jsonl(lines: list[dict[str, object]]) -> bytes:
    return "".join(json.dumps(line, separators=(",", ":")) + "\n" for line in lines).encode()


def pack(
    folder: Path,
    lines: list[dict[str, object]],
    *,
    extra: dict[str, bytes] | None = None,
    unlisted: dict[str, bytes] | None = None,
    head: dict[str, object] | None = None,
    events: bytes | None = None,
) -> Path:
    """A ZIP shaped like EvidencePack's: files, then a manifest with each one's size and SHA-256."""
    files = {"items.csv": b"item_id,system\n1,GitHub\n", v.AUDIT_EVENTS: jsonl(lines) if events is None else events}
    files.update(extra or {})
    manifest = {
        "campaignId": CAMPAIGN,
        "auditHead": head or {"seq": lines[-1]["seq"], "hash": lines[-1]["hash"]},
        "files": [
            {"name": name, "bytes": len(content), "sha256": hashlib.sha256(content).hexdigest()}
            for name, content in files.items()
        ],
    }
    path = folder / "evidence.zip"
    with zipfile.ZipFile(path, "w") as z:
        for name, content in {**files, **(unlisted or {})}.items():
            z.writestr(name, content)
        z.writestr(v.MANIFEST, json.dumps(manifest, indent=2))
    return path


class CanonicalFormTests(unittest.TestCase):
    def test_the_documented_example_from_the_csharp_tests(self) -> None:
        # The same event as AuditHashTests.TheHashedBytesAreExactlyTheDocumentedForm.
        line = {
            "id": "01937a6e-6b8c-7c2f-9a41-3f1d2e8b5c10",
            "at": "2026-12-04T09:30:15.123456Z",
            "actorUserId": ACTOR,
            "action": "user.role_changed",
            "targetType": "user",
            "targetId": "01937a6e-0000-7000-8000-000000000002",
            "data": {"role": "auditor"},
            "prevHash": ZERO,
        }
        canonical = (
            b'{"action":"user.role_changed","actor":"01937a6e-0000-7000-8000-000000000001",'
            b'"at":"2026-12-04T09:30:15.123456Z","data":{"role":"auditor"},'
            b'"id":"01937a6e-6b8c-7c2f-9a41-3f1d2e8b5c10","target_id":"01937a6e-0000-7000-8000-000000000002",'
            b'"target_type":"user"}'
        )
        self.assertEqual(canonical, v.canonical_event(line))
        self.assertEqual(hashlib.sha256(bytes(32) + canonical).hexdigest(), v.event_hash(line))

    def test_unicode_and_large_numbers_match_the_csharp_tests(self) -> None:
        data = v.parse_line('{"s":"café 🔒","n":-9223372036854775808}')
        self.assertEqual('{"n":-9223372036854775808,"s":"caf\\u00E9 \\uD83D\\uDD12"}', v.canonical_data(data))

    def test_strings_are_escaped_like_system_text_json(self) -> None:
        self.assertEqual(
            '"a\\u0022\\u0026\\u0027\\u002B\\u003C\\u003E\\u0060\\\\\\b\\t\\n\\f\\r\\u0001\\u007F~z"',
            v.json_string("a\"&'+<>`\\\b\t\n\f\r\x01\x7f~z"),
        )

    def test_keys_sort_by_utf16_code_unit_not_code_point(self) -> None:
        # U+1F512 is D83D DD12 in UTF-16, which sorts before U+FFFF; by code point it would come after.
        self.assertEqual('{"\\uD83D\\uDD12":1,"\\uFFFF":2}', v.canonical_data({"\uffff": 2, "\U0001f512": 1}))

    def test_jsonb_spacing_and_key_order_give_the_same_hash(self) -> None:
        written = event(1, ZERO, data='{"b":1,"a":{"y":true,"x":null},"c":["z","y"]}')
        stored = event(1, ZERO, data='{"a": {"x": null, "y": true}, "b": 1, "c": ["z", "y"]}')
        self.assertEqual(written["hash"], stored["hash"])

    def test_upper_case_guids_hash_as_the_server_would(self) -> None:
        lower = event(1, ZERO)
        upper = event(1, ZERO, id=str(lower["id"]).upper())
        self.assertEqual(lower["hash"], upper["hash"])

    def test_a_null_actor_and_target_are_hashed_as_null(self) -> None:
        line = event(1, ZERO, actorUserId=None, targetId=None)
        self.assertIn(b'"actor":null', v.canonical_event(line))
        self.assertIn(b'"target_id":null', v.canonical_event(line))

    def test_input_the_server_never_stores_is_refused(self) -> None:
        for raw in [
            '{"a":1,"a":2}',
            '{"a":1.5}',
            '{"a":1.0}',
            '{"a":1e2}',
            '{"a":NaN}',
            '{"a":Infinity}',
            '{"a":"x\\u0000y"}',
            '{"a\\u0000":1}',
            '{"a":"\\ud800"}',
            '{"a":9223372036854775808}',
            '{"a":',
            "[]",
        ]:
            with self.subTest(raw=raw), self.assertRaises(v.PackError):
                v.canonical_data(v.parse_line(raw))

    def test_data_nested_past_the_server_limit_is_refused(self) -> None:
        self.assertEqual(64, v.MAX_DEPTH)
        v.canonical_data(json.loads("[" * 63 + "]" * 63))
        with self.assertRaises(v.PackError):
            v.canonical_data(json.loads("[" * 65 + "]" * 65))

    def test_very_deep_json_is_refused_not_crashed_on(self) -> None:
        with self.assertRaises(v.PackError):
            v.parse_line('{"a":' + "[" * 100_000 + "]" * 100_000 + "}")

    def test_malformed_fields_are_refused(self) -> None:
        good = event(1, ZERO)
        for key, value in [
            ("id", "not-a-guid"),
            ("actorUserId", 5),
            ("at", "2026-12-04T09:30:15Z"),
            ("at", "2026-12-04T09:30:15.123456+05:00"),
            ("action", None),
            ("prevHash", "AB" * 32),
            ("prevHash", "00"),
            ("data", "{}"),
        ]:
            with self.subTest(key=key, value=value), self.assertRaises(v.PackError):
                v.event_hash({**good, key: value})
        missing = dict(good)
        del missing["targetId"]
        with self.assertRaises(v.PackError):
            v.event_hash(missing)


class PackTests(unittest.TestCase):
    def setUp(self) -> None:
        self.folder = Path(self.enterContext(tempfile.TemporaryDirectory()))

    def check(self, path: Path) -> list[str]:
        return v.check_pack(path)[0]

    def test_a_good_pack_passes(self) -> None:
        problems, summary = v.check_pack(pack(self.folder, chain(3, 4, 5, 9, 10)))
        self.assertEqual([], problems)
        self.assertEqual(
            "2 files match manifest.json; 5 audit events rehashed, 3 links between consecutive events checked; "
            "audit head seq 10",
            summary,
        )

    def test_a_changed_event_is_caught(self) -> None:
        lines = chain(1, 2)
        lines[0]["data"] = {"role": "admin"}
        self.assertIn(
            "audit-events.jsonl line 1 (seq 1): hash doesn't match its contents", self.check(pack(self.folder, lines))
        )

    def test_a_rehashed_event_still_breaks_the_link_to_the_next(self) -> None:
        lines = chain(1, 2)
        lines[0] = event(1, ZERO, data='{"role":"admin"}')
        self.assertEqual(
            ["audit-events.jsonl line 2 (seq 2): prevHash isn't the hash of seq 1"],
            self.check(pack(self.folder, lines)),
        )

    def test_a_removed_event_between_consecutive_seqs_is_caught(self) -> None:
        lines = chain(1, 2, 3)
        del lines[1]
        lines[1] = event(2, str(lines[1]["prevHash"]))  # renumbered to hide the gap
        self.assertEqual(
            ["audit-events.jsonl line 2 (seq 2): prevHash isn't the hash of seq 1"],
            self.check(pack(self.folder, lines)),
        )

    def test_seq_must_go_up(self) -> None:
        lines = chain(5, 6)
        lines.append(event(4, ZERO))
        problems = self.check(pack(self.folder, lines, head={"seq": 4, "hash": lines[-1]["hash"]}))
        self.assertEqual(["audit-events.jsonl line 3: seq 4 doesn't come after 6"], problems)

    def test_an_unreadable_line_is_reported_and_the_rest_still_checked(self) -> None:
        lines = chain(1, 2, 3)
        events = jsonl(lines).replace(
            json.dumps(lines[1], separators=(",", ":")).encode(), b'{"seq":2,"data":{"a":1.5}}'
        )
        problems = self.check(pack(self.folder, lines, events=events))
        self.assertEqual(1, len(problems))
        self.assertIn("line 2", problems[0])

    def test_a_changed_file_is_caught(self) -> None:
        path = pack(self.folder, chain(1))
        tampered = self.folder / "tampered.zip"
        with zipfile.ZipFile(path) as old, zipfile.ZipFile(tampered, "w") as new:
            for info in old.infolist():
                content = old.read(info)
                new.writestr(info, content.replace(b"GitHub", b"GitLab") if info.filename == "items.csv" else content)
        self.assertEqual(["items.csv: SHA-256 doesn't match manifest.json"], self.check(tampered))

    def test_added_and_missing_files_are_caught(self) -> None:
        path = pack(self.folder, chain(1), unlisted={"extra.csv": b"x"})
        self.assertEqual(["extra.csv is in the ZIP but not in manifest.json"], self.check(path))

        path = pack(self.folder, chain(1), extra={"gone.csv": b"x"})
        with zipfile.ZipFile(path) as old:
            kept = {i.filename: old.read(i) for i in old.infolist() if i.filename != "gone.csv"}
        with zipfile.ZipFile(path, "w") as new:
            for name, content in kept.items():
                new.writestr(name, content)
        self.assertEqual(["gone.csv is in manifest.json but not in the ZIP"], self.check(path))

    def test_the_head_must_be_the_last_event(self) -> None:
        lines = chain(1, 2)
        problems = self.check(pack(self.folder, lines, head={"seq": 1, "hash": lines[0]["hash"]}))
        self.assertEqual(
            ["manifest.json's auditHead (seq 1) isn't the last line of audit-events.jsonl (seq 2)"], problems
        )

    def test_names_with_control_characters_are_printed_safely(self) -> None:
        path = pack(self.folder, chain(1), unlisted={"x\x1b[2Jy.csv": b"x"})
        self.assertEqual(["x\\u001b[2Jy.csv is in the ZIP but not in manifest.json"], self.check(path))

    def test_duplicate_entries_are_refused(self) -> None:
        path = pack(self.folder, chain(1))
        with zipfile.ZipFile(path, "a") as z, warnings.catch_warnings():
            warnings.simplefilter("ignore", UserWarning)  # zipfile warns, then writes it anyway
            z.writestr("items.csv", b"other")
        with self.assertRaisesRegex(v.PackError, "more than one entry named items.csv"):
            self.check(path)

    def test_files_over_the_size_cap_are_refused_before_reading(self) -> None:
        path = pack(self.folder, chain(1), extra={"big.csv": b"0" * 5000})
        with mock.patch.object(v, "MAX_FILE_BYTES", 4096), self.assertRaisesRegex(v.PackError, "big.csv is larger"):
            self.check(path)

    def test_not_a_zip_or_no_manifest(self) -> None:
        (self.folder / "x.zip").write_bytes(b"not a zip")
        with self.assertRaisesRegex(v.PackError, "can't open"):
            self.check(self.folder / "x.zip")
        with zipfile.ZipFile(self.folder / "y.zip", "w") as z:
            z.writestr("items.csv", b"")
        with self.assertRaisesRegex(v.PackError, "no manifest.json"):
            self.check(self.folder / "y.zip")


class MainTests(unittest.TestCase):
    def setUp(self) -> None:
        self.folder = Path(self.enterContext(tempfile.TemporaryDirectory()))

    def run_main(self, *args: str) -> tuple[int, str, str]:
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = v.main(list(args))
        return code, out.getvalue(), err.getvalue()

    def test_exit_codes(self) -> None:
        good = pack(self.folder, chain(1, 2))
        code, out, _ = self.run_main(str(good))
        self.assertEqual(0, code)
        self.assertTrue(out.startswith("OK: 2 files match"))

        lines = chain(1, 2)
        lines[1]["action"] = "campaign.closed"
        code, out, _ = self.run_main(str(pack(self.folder, lines)))
        self.assertEqual(1, code)
        self.assertIn("FAIL audit-events.jsonl line 2", out)
        self.assertIn("1 problems found.", out)

        code, _, err = self.run_main(str(self.folder / "missing.zip"))
        self.assertEqual(2, code)
        self.assertIn("can't open", err)

        self.assertEqual(2, self.run_main()[0])


if __name__ == "__main__":
    unittest.main()
