"""Check an evidence pack offline, with the Python standard library only.

    python -I scripts/verify_evidence.py evidence-<campaign id>.zip

What it checks:
- manifest.json lists every other file in the ZIP, and each file's size and SHA-256 match.
- Every line of audit-events.jsonl hashes to its own `hash`, recomputed from its `prevHash` and its
  fields as described in docs/AUDIT_HASH.md.
- Where two lines have consecutive seq numbers, the second line's prevHash is the first line's hash.
  The pack holds only one campaign's events, so lines with a gap between them can't be linked here.
- The manifest's audit head is the last line of audit-events.jsonl (the export's own event).

Exit code 0 when everything matches, 1 when something doesn't (each problem is printed), 2 when the
file can't be read as an evidence pack at all.
"""

import hashlib
import json
import re
import sys
import zipfile
from pathlib import Path

MANIFEST = "manifest.json"
AUDIT_EVENTS = "audit-events.jsonl"
MAX_FILE_BYTES = 256 * 1024 * 1024
# System.Text.Json's default reader limit: data nested deeper than this never reached the database.
MAX_DEPTH = 64

GUID = re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")
TIMESTAMP = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{6}Z")
HEX_HASH = re.compile(r"[0-9a-f]{64}")

# Printable ASCII that System.Text.Json's default encoder writes as itself. It escapes the rest,
# including " & ' + < > ` which are safe in JSON but not in HTML.
_PLAIN = frozenset(chr(c) for c in range(0x20, 0x7F)) - set("\"&'+<>`\\")
_SHORT = {"\b": "\\b", "\t": "\\t", "\n": "\\n", "\f": "\\f", "\r": "\\r", "\\": "\\\\"}


class PackError(Exception):
    """The input isn't something the server could have produced; the hash can't be recomputed."""


def json_string(text: str) -> str:
    out = ['"']
    for ch in text:
        if ch in _PLAIN:
            out.append(ch)
        elif ch in _SHORT:
            out.append(_SHORT[ch])
        elif ch == "\0":
            raise PackError("a null character, which the server never stores")
        elif 0xD800 <= ord(ch) <= 0xDFFF:
            raise PackError("an unpaired surrogate, which isn't valid text")
        else:
            units = ch.encode("utf-16-be")
            out.extend(f"\\u{int.from_bytes(units[i : i + 2], 'big'):04X}" for i in range(0, len(units), 2))
    out.append('"')
    return "".join(out)


def canonical_data(value: object, depth: int = 1) -> str:
    """The data object as AuditHash.CanonicalData writes it: keys in UTF-16 ordinal order, no spaces."""
    if depth > MAX_DEPTH:
        raise PackError(f"data nested more than {MAX_DEPTH} levels deep")
    if isinstance(value, dict):
        # .NET compares strings by UTF-16 code unit; Python by code point. They differ for keys
        # with characters above U+FFFF, so sort on the UTF-16 bytes.
        keys = sorted(value, key=lambda k: k.encode("utf-16-be", "surrogatepass"))
        return "{" + ",".join(f"{json_string(k)}:{canonical_data(value[k], depth + 1)}" for k in keys) + "}"
    if isinstance(value, list):
        return "[" + ",".join(canonical_data(v, depth + 1) for v in value) + "]"
    if isinstance(value, str):
        return json_string(value)
    if value is True:
        return "true"
    if value is False:
        return "false"
    if value is None:
        return "null"
    if isinstance(value, int):
        if not -(2**63) <= value < 2**63:
            raise PackError(f"number {value} is outside the 64-bit range the server accepts")
        return str(value)
    raise PackError(f"unexpected value of type {type(value).__name__}")


def canonical_event(line: dict[str, object]) -> bytes:
    """The bytes hashed after prevHash, built from one line of audit-events.jsonl."""
    if not isinstance(line.get("data"), dict):
        raise PackError("data must be a JSON object")
    fields = [
        ("action", _text(line, "action")),
        ("actor", _guid_or_null(line, "actorUserId")),
        ("at", json_string(_timestamp(line))),
        ("data", canonical_data(line["data"])),
        ("id", _guid(line, "id")),
        ("target_id", _guid_or_null(line, "targetId")),
        ("target_type", _text(line, "targetType")),
    ]
    return ("{" + ",".join(f'"{name}":{value}' for name, value in fields) + "}").encode()


def event_hash(line: dict[str, object]) -> str:
    prev = _hex(line, "prevHash")
    return hashlib.sha256(bytes.fromhex(prev) + canonical_event(line)).hexdigest()


def parse_line(text: str) -> dict[str, object]:
    """One JSON line, refusing what the server's parser refuses: duplicate keys, decimals, NaN."""
    try:
        value = json.loads(
            text, object_pairs_hook=_no_duplicates, parse_float=_no_decimals, parse_constant=_no_decimals
        )
    except (ValueError, RecursionError) as e:
        raise PackError(f"not valid JSON: {e}") from None
    if not isinstance(value, dict):
        raise PackError("not a JSON object")
    return value


def check_events(content: bytes) -> tuple[list[str], int, int, dict[str, object] | None]:
    """Problems found, lines checked, links checked, and the last line."""
    problems: list[str] = []
    try:
        text = content.decode("utf-8")
    except UnicodeDecodeError:
        return [f"{AUDIT_EVENTS} isn't UTF-8"], 0, 0, None
    lines = text.split("\n")
    if lines and lines[-1] == "":
        lines.pop()
    previous: dict[str, object] | None = None
    links = 0
    for number, raw in enumerate(lines, start=1):
        where = f"{AUDIT_EVENTS} line {number}"
        try:
            line = parse_line(raw)
            seq = line.get("seq")
            if not isinstance(seq, int) or isinstance(seq, bool):
                raise PackError("seq must be a whole number")
            if event_hash(line) != _hex(line, "hash"):
                problems.append(f"{where} (seq {seq}): hash doesn't match its contents")
        except PackError as e:
            problems.append(f"{where}: {e}")
            previous = None
            continue
        if previous is not None:
            if seq <= previous["seq"]:
                problems.append(f"{where}: seq {seq} doesn't come after {previous['seq']}")
            elif seq == previous["seq"] + 1:
                links += 1
                if line["prevHash"] != previous["hash"]:
                    problems.append(f"{where} (seq {seq}): prevHash isn't the hash of seq {previous['seq']}")
        previous = line
    return problems, len(lines), links, previous


def check_pack(path: Path) -> tuple[list[str], str]:
    """Problems found, and a one-line summary of what was checked."""
    try:
        archive = zipfile.ZipFile(path)
    except (OSError, zipfile.BadZipFile) as e:
        raise PackError(f"can't open {path} as a ZIP: {e}") from None
    with archive:
        infos = archive.infolist()
        names = [i.filename for i in infos]
        duplicates = sorted({n for n in names if names.count(n) > 1})
        if duplicates:
            raise PackError(f"the ZIP has more than one entry named {', '.join(map(_safe, duplicates))}")
        if MANIFEST not in names:
            raise PackError(f"the ZIP has no {MANIFEST}")
        files = {i.filename: _read(archive, i) for i in infos}

    problems: list[str] = []
    manifest = parse_line(files[MANIFEST].decode("utf-8", errors="replace"))
    listed = manifest.get("files")
    if not isinstance(listed, list):
        raise PackError(f"{MANIFEST} has no files list")
    seen: set[str] = set()
    for entry in listed:
        name = entry.get("name") if isinstance(entry, dict) else None
        if not isinstance(name, str):
            problems.append(f"{MANIFEST}: a files entry has no name")
            continue
        seen.add(name)
        if name not in files or name == MANIFEST:
            problems.append(f"{_safe(name)} is in {MANIFEST} but not in the ZIP")
            continue
        content = files[name]
        if entry.get("bytes") != len(content):
            problems.append(f"{_safe(name)}: {len(content):,} bytes, {MANIFEST} says {_safe(str(entry.get('bytes')))}")
        if entry.get("sha256") != hashlib.sha256(content).hexdigest():
            problems.append(f"{_safe(name)}: SHA-256 doesn't match {MANIFEST}")
    for name in sorted(set(files) - seen - {MANIFEST}):
        problems.append(f"{_safe(name)} is in the ZIP but not in {MANIFEST}")

    if AUDIT_EVENTS not in files:
        return [*problems, f"the ZIP has no {AUDIT_EVENTS}"], ""
    found, count, links, last = check_events(files[AUDIT_EVENTS])
    problems += found
    head = manifest.get("auditHead")
    if not isinstance(head, dict) or last is None:
        problems.append(f"{MANIFEST}'s auditHead can't be compared with {AUDIT_EVENTS}")
    elif head.get("seq") != last.get("seq") or head.get("hash") != last.get("hash"):
        problems.append(
            f"{MANIFEST}'s auditHead (seq {_safe(str(head.get('seq')))}) isn't the last line of {AUDIT_EVENTS} "
            f"(seq {_safe(str(last.get('seq')))})"
        )
    summary = (
        f"{len(seen)} files match {MANIFEST}; {count} audit events rehashed, {links} links between consecutive "
        f"events checked; audit head seq {_safe(str(head.get('seq') if isinstance(head, dict) else None))}"
    )
    return problems, summary


def main(argv: list[str]) -> int:
    if len(argv) != 1:
        print("usage: python -I scripts/verify_evidence.py EVIDENCE.zip", file=sys.stderr)
        return 2
    try:
        problems, summary = check_pack(Path(argv[0]))
    except PackError as e:
        print(f"verify_evidence: {_safe(str(e))}", file=sys.stderr)
        return 2
    for problem in problems:
        print(f"FAIL {problem}")
    if problems:
        print(f"{len(problems)} problems found.")
        return 1
    print(f"OK: {summary}")
    return 0


def _read(archive: zipfile.ZipFile, info: zipfile.ZipInfo) -> bytes:
    # The declared size is checked first, and reading stops past it, so a ZIP bomb can't fill memory.
    if info.file_size > MAX_FILE_BYTES:
        raise PackError(f"{_safe(info.filename)} is larger than {MAX_FILE_BYTES // (1024 * 1024)} MiB")
    try:
        with archive.open(info) as f:
            content = f.read(MAX_FILE_BYTES + 1)
    except (OSError, zipfile.BadZipFile, RuntimeError) as e:
        raise PackError(f"can't read {_safe(info.filename)}: {e}") from None
    if len(content) > MAX_FILE_BYTES:
        raise PackError(f"{_safe(info.filename)} is larger than {MAX_FILE_BYTES // (1024 * 1024)} MiB")
    return content


def _text(line: dict[str, object], key: str) -> str:
    value = line.get(key)
    if not isinstance(value, str):
        raise PackError(f"{key} must be text")
    return json_string(value)


def _guid(line: dict[str, object], key: str) -> str:
    value = line.get(key)
    if not isinstance(value, str) or not GUID.fullmatch(value):
        raise PackError(f"{key} must be a GUID")
    return json_string(value.lower())


def _guid_or_null(line: dict[str, object], key: str) -> str:
    if key not in line:
        raise PackError(f"{key} is missing")
    return "null" if line[key] is None else _guid(line, key)


def _timestamp(line: dict[str, object]) -> str:
    value = line.get("at")
    if not isinstance(value, str) or not TIMESTAMP.fullmatch(value):
        raise PackError("at must be a UTC time with six decimal places, like 2026-12-04T09:30:15.123456Z")
    return value


def _hex(line: dict[str, object], key: str) -> str:
    value = line.get(key)
    if not isinstance(value, str) or not HEX_HASH.fullmatch(value):
        raise PackError(f"{key} must be 64 lower-case hex characters")
    return value


def _no_duplicates(pairs: list[tuple[str, object]]) -> dict[str, object]:
    out: dict[str, object] = {}
    for key, value in pairs:
        if key in out:
            raise PackError(f"duplicate key {_safe(key)}")
        out[key] = value
    return out


def _no_decimals(text: str) -> object:
    raise PackError(f"number {_safe(text)} isn't a whole number; the server only stores whole numbers")


def _safe(text: str) -> str:
    """Names and values come from the file; keep control characters away from the terminal."""
    return "".join(ch if ch.isprintable() else f"\\u{ord(ch):04x}" for ch in text)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
