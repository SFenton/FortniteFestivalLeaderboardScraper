#!/usr/bin/env python3
"""Parse deterministic tandem sign-off and validation verdicts."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Tuple

# region Configuration

SCHEMA = "fst.tandem-signoff/v1"

# endregion


# region Verdict parsing


def _unwrap(line: str) -> str:
    """Strip supported symmetric outer Markdown wrappers.

    Args:
        line: Already-trimmed final non-empty line.

    Returns:
        The line with any balanced ``**``, ``__`` or backtick wrapper removed.
    """
    value = line.strip()
    for wrapper in ("**", "__", "`"):
        while value.startswith(wrapper) and value.endswith(wrapper) and len(value) >= len(wrapper) * 2:
            value = value[len(wrapper):-len(wrapper)].strip()
    return value


def last_nonempty_line(path: Path) -> Tuple[str, Optional[str]]:
    """Read a verdict file and return its display path and raw final line.

    Args:
        path: Verdict text file.

    Returns:
        ``(absolute path, final non-empty line)``; the line is ``None`` when the
        file is missing, unreadable or empty.
    """
    displayed = str(path.expanduser().resolve())
    try:
        lines = path.expanduser().read_text(encoding="utf-8").splitlines()
    except (OSError, UnicodeError):
        return displayed, None
    for line in reversed(lines):
        if line.strip():
            return displayed, line.strip(" \t\r\n")
    return displayed, None


def parse_verdict(kind: str, path: Path) -> Dict[str, str]:
    """Parse one sign-off or validation file.

    Args:
        kind: ``signoff`` or ``validation``.
        path: Input verdict file.

    Returns:
        JSON-ready verdict record.
    """
    displayed, raw = last_nonempty_line(path)
    value = _unwrap(raw) if raw is not None else ""
    if kind == "signoff":
        if value == "SIGN-OFF: APPROVED":
            verdict = "APPROVED"
        elif value in {"SIGN-OFF: CHANGES_REQUESTED", "SIGN-OFF: CHANGES-REQUESTED"}:
            verdict = "CHANGES_REQUESTED"
        else:
            verdict = "MISSING"
    else:
        if value in {"VALIDATION: PASS", "VALIDATION: GREEN"}:
            verdict = "PASS"
        elif value in {"VALIDATION: FAIL", "VALIDATION: RED"}:
            verdict = "FAIL"
        else:
            verdict = "MISSING"
    return {
        "file": displayed,
        "rawLine": raw or "",
        "verdict": verdict,
    }


# endregion


# region Commands


def check(kind: str, files: Sequence[Path]) -> Tuple[Dict[str, object], int]:
    """Evaluate verdicts and deterministically aggregate them.

    Args:
        kind: ``signoff`` or ``validation``.
        files: Verdict files in input order.

    Returns:
        JSON document and CLI exit code.
    """
    verdicts = [parse_verdict(kind, path) for path in files]
    if kind == "signoff":
        values = [item["verdict"] for item in verdicts]
        missing = len(files) < 2 or "MISSING" in values
        if missing:
            status, code = "missing", 2
        elif "CHANGES_REQUESTED" in values:
            status, code = "changes_requested", 1
        else:
            status, code = "approved", 0
        unanimous = code == 0
    else:
        value = verdicts[0]["verdict"] if len(verdicts) == 1 else "MISSING"
        if len(files) != 1 or value == "MISSING":
            status, code = "missing", 2
        elif value == "FAIL":
            status, code = "fail", 1
        else:
            status, code = "pass", 0
        unanimous = code == 0
    return {
        "schema": SCHEMA,
        "kind": kind,
        "unanimous": unanimous,
        "status": status,
        "verdicts": verdicts,
        "exitCode": code,
    }, code


class ArgumentParser(argparse.ArgumentParser):
    """Parser that uses the contract's usage exit code."""

    def error(self, message: str) -> None:
        """Print a terse usage error and exit with code 2."""
        self.print_usage(sys.stderr)
        print("%s: error: %s" % (self.prog, message), file=sys.stderr)
        raise SystemExit(2)


def build_parser() -> argparse.ArgumentParser:
    """Create the tandem sign-off CLI parser."""
    parser = ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    check_parser = sub.add_parser("check")
    check_parser.add_argument("--kind", choices=("signoff", "validation"), required=True)
    check_parser.add_argument("files", nargs="+", type=Path)
    check_parser.add_argument("--json", action="store_true")
    return parser


def main(argv: Optional[List[str]] = None) -> int:
    """Run the tandem sign-off CLI."""
    args = build_parser().parse_args(argv)
    document, code = check(args.kind, args.files)
    if args.json:
        print(json.dumps(document, sort_keys=True))
    else:
        print(
            "%s: %s" % (args.kind, document["status"]),
            file=sys.stderr,
        )
    return code


# endregion


if __name__ == "__main__":
    sys.exit(main())
