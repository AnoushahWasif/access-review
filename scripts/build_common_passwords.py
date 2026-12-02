"""Rebuild src/AccessReview.Core/Accounts/common-passwords.txt from SecLists.

Keeps entries of 12 or more printable characters (shorter ones already fail the length rule),
lower-cased and de-duplicated in source order. Standard library only:

    python -I scripts/build_common_passwords.py path/to/Pwdb_top-1000000.txt
"""

import hashlib
import sys
from pathlib import Path

SOURCE_SHA256 = "e9a88f67aafe65496682dc374559ee714e978bee50314767494c3e37a18c9fc8"
OUTPUT = Path(__file__).resolve().parent.parent / "src/AccessReview.Core/Accounts/common-passwords.txt"


def main() -> None:
    raw = Path(sys.argv[1]).read_bytes()
    if hashlib.sha256(raw).hexdigest() != SOURCE_SHA256:
        sys.exit("Source file doesn't match the pinned SHA-256; refusing to build from it.")

    seen = set()
    kept = []
    for line in raw.decode("utf-8", errors="replace").splitlines():
        if len(line) >= 12 and line.isprintable():
            key = line.lower()
            if key not in seen:
                seen.add(key)
                kept.append(key)

    OUTPUT.write_text("\n".join(kept) + "\n", encoding="utf-8", newline="\n")
    print(f"{len(kept)} passwords written to {OUTPUT}")


if __name__ == "__main__":
    main()
