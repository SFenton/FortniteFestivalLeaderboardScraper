#!/usr/bin/env python3
"""Tests for deterministic tandem verdict parsing."""

import json
import sys
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

sys.path.insert(0, str(Path(__file__).resolve().parent))
import tandem_signoff


class SignoffTests(unittest.TestCase):
    """Sign-off unanimity and exit precedence are deterministic."""

    def file(self, root, name, text):
        path = Path(root) / name
        path.write_text(text, encoding="utf-8")
        return path

    def test_wrappers_and_last_nonempty_line(self):
        with TemporaryDirectory() as root:
            one = self.file(root, "one.txt", "noise\n**SIGN-OFF: APPROVED**\n\n")
            two = self.file(root, "two.txt", "__SIGN-OFF: APPROVED__\n")
            document, code = tandem_signoff.check("signoff", [one, two])
        self.assertEqual(code, 0)
        self.assertTrue(document["unanimous"])
        self.assertEqual(document["status"], "approved")

    def test_missing_precedes_changes_requested(self):
        with TemporaryDirectory() as root:
            one = self.file(root, "one.txt", "SIGN-OFF: CHANGES-REQUESTED\n")
            two = self.file(root, "two.txt", "SIGN-OFF: approved\n")
            document, code = tandem_signoff.check("signoff", [one, two])
        self.assertEqual(code, 2)
        self.assertEqual(document["status"], "missing")

    def test_changes_requested_and_unreadable(self):
        with TemporaryDirectory() as root:
            one = self.file(root, "one.txt", "SIGN-OFF: APPROVED\n")
            two = self.file(root, "two.txt", "SIGN-OFF: CHANGES_REQUESTED\n")
            document, code = tandem_signoff.check("signoff", [one, two])
            self.assertEqual(code, 1)
            self.assertFalse(document["unanimous"])
            missing, missing_code = tandem_signoff.check(
                "signoff", [one, Path(root) / "missing"]
            )
        self.assertEqual(missing_code, 2)
        self.assertEqual(missing["status"], "missing")


class ValidationTests(unittest.TestCase):
    """Validation requires exactly one strict final verdict."""

    def test_pass_and_fail_aliases(self):
        with TemporaryDirectory() as root:
            path = Path(root) / "validation.txt"
            path.write_text("`VALIDATION: GREEN`\n", encoding="utf-8")
            document, code = tandem_signoff.check("validation", [path])
            self.assertEqual(code, 0)
            self.assertEqual(document["status"], "pass")
            path.write_text("VALIDATION: RED\n", encoding="utf-8")
            document, code = tandem_signoff.check("validation", [path])
            self.assertEqual(code, 1)
            self.assertEqual(document["status"], "fail")

    def test_exactly_one_file_is_required(self):
        with TemporaryDirectory() as root:
            one = Path(root) / "one"
            two = Path(root) / "two"
            one.write_text("VALIDATION: PASS\n", encoding="utf-8")
            two.write_text("VALIDATION: PASS\n", encoding="utf-8")
            document, code = tandem_signoff.check("validation", [one, two])
        self.assertEqual(code, 2)
        self.assertEqual(document["status"], "missing")

    def test_json_schema(self):
        with TemporaryDirectory() as root:
            path = Path(root) / "result"
            path.write_text("VALIDATION: PASS\n", encoding="utf-8")
            document, _ = tandem_signoff.check("validation", [path])
        encoded = json.loads(json.dumps(document))
        self.assertEqual(encoded["schema"], "fst.tandem-signoff/v1")


if __name__ == "__main__":
    unittest.main()
