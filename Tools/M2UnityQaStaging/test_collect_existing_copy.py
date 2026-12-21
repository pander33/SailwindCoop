"""Synthetic-only tests for the existing-copy read-only collector."""
from contextlib import redirect_stderr
from dataclasses import replace
from io import StringIO
import json
import unittest
from unittest.mock import patch
from uuid import UUID

from collect_existing_copy import (
    APP_INFO, MANAGED, STOCK_MANAGED_SHA, BASE_FILES, COMPANY, OWNED_EDIT_FILES, decode_pins, main,
    observe_inputs, parse_app_info, playersettings_product, require_fresh_child,
)
from windows_paths import PhysicalPath


def fixture():
    doc = {"format": 1}
    for number, tag in enumerate("AB", 1):
        doc[tag] = {
            "root": "D:/FictionalQA/client" + tag,
            "volume": "99999999-9999-9999-9999-999999999999",
            "serial": 7,
            "id": str(number) * 32,
            "product": "FictionalOld" + tag,
            "files": {p: "a" * 64 for p in BASE_FILES + OWNED_EDIT_FILES},
        }
        doc[tag]["files"][MANAGED] = STOCK_MANAGED_SHA
        doc[tag]["files"][APP_INFO] = str(number) * 64
    return doc


def read_fixture(doc):
    return decode_pins(json.dumps(doc).encode())


class CollectorTests(unittest.TestCase):
    def test_receipt_rejects_duplicate_wrong_version_extra_and_stock(self):
        for text in (b'{"format":1,"format":1}', b'{"format":true,"A":{},"B":{}}'):
            with self.assertRaises(ValueError):
                decode_pins(text)
        for key, value in (("elsewhere", True), ("product", "Sailwind"), ("id", "0" * 32),
                           ("root", r"\\server\share\copy"), ("serial", True)):
            with self.subTest(key=key):
                doc = fixture()
                doc["A"][key] = value
                with self.assertRaises(ValueError):
                    read_fixture(doc)

    def test_app_info_rejects_extra_lines_other_company_and_path_values(self):
        for sample in ("Elsewhere\nGood\n", COMPANY + "\nGood\nExtra", COMPANY + "\n../bad\n",
                       COMPANY + "\rGood", COMPANY + "\vGood", COMPANY + "\u0085Good",
                       COMPANY + "\u2028Good", COMPANY + "\nGood\0", COMPANY + "\r\nGood\n"):
            with self.assertRaises(ValueError):
                parse_app_info(sample.encode())
        self.assertEqual(parse_app_info((COMPANY + "\r\nGood\r\n").encode()), "Good")

    def test_receipt_requires_trusted_managed_pin_and_matching_common_executables(self):
        self.assertNotEqual(read_fixture(fixture())["A"][4][APP_INFO], read_fixture(fixture())["B"][4][APP_INFO])
        for names, selected in (("AB", MANAGED), ("B", "Sailwind.exe")):
            with self.subTest(file=selected):
                doc = fixture()
                for name in names:
                    doc[name]["files"][selected] = "f" * 64
                with self.assertRaises(ValueError):
                    read_fixture(doc)

    def test_cli_errors_do_not_echo_private_inputs(self):
        secret = "D:/Secret/fictional-input"
        args = ["--copy-a", secret, "--copy-b", secret, "--pins", secret,
                "--pins-sha", "a" * 64, "--launcher-temp", secret, "--run", "9" * 32]
        for argv in (["--copy-a", secret], args + ["--unknown=" + secret],
                     ["--" + secret], ["--copy-a", "--" + secret]):
            capture = StringIO()
            with redirect_stderr(capture), self.assertRaises(SystemExit) as failure:
                main(argv)
            self.assertEqual(failure.exception.code, 2)
            self.assertNotIn(secret, capture.getvalue())

    def test_parser_refuses_unapproved_version_before_loading_package(self):
        with patch("collect_existing_copy.version", return_value="0.0"):
            with self.assertRaisesRegex(ValueError, "version"):
                playersettings_product(b"ignored")

    def test_require_exact_absent_child_with_same_anchor(self):
        volume = UUID("99999999-9999-9999-9999-999999999999")
        for parent_tail in ((), ("namespace",)):
            parent = PhysicalPath(volume, ("temp", "namespace"), (7, b"pin"), parent_tail)
            child = PhysicalPath(volume, ("temp", "namespace", "run"), parent.anchor_id,
                                 parent_tail + ("run",))
            require_fresh_child(child, parent, "run")
            for bad in (replace(child, anchor_id=(7, b"wrong")),
                        replace(child, parts=("temp", "unrelated", "run")),
                        replace(child, absent=())):
                with self.assertRaises(ValueError):
                    require_fresh_child(bad, parent, "run")

    def test_both_roots_checked_before_any_native_byte(self):
        pins = read_fixture(fixture())
        roots = {tag: p[0] for tag, p in pins.items()}
        physical = {tag: PhysicalPath(p[1], ("fictionalqa", "client" + tag.lower()), p[2])
                    for tag, p in pins.items()}
        calls = []

        def read(path, digest, *, limit, pinned_root, pinned_tail):
            tag = path.parts[2][-1]
            self.assertEqual(pinned_root, physical[tag])
            self.assertEqual(path, roots[tag].joinpath(*pinned_tail))
            self.assertEqual(digest, pins[tag][4]["/".join(pinned_tail)])
            self.assertGreater(limit, 0)
            calls.append("/".join(pinned_tail))
            return (COMPANY + "\nFictionalOld" + tag + "\n").encode() if path.name == "app.info" else tag.encode()

        wrong = dict(physical, B=replace(physical["B"], anchor_id=(7, b"wrong")))
        with self.assertRaisesRegex(ValueError, "pin"):
            observe_inputs(roots, wrong, pins, read=read)
        self.assertEqual(calls, [])
        for bad in ("pin", "app.info"):
            with self.subTest(late_B_failure=bad):
                def broken_read(path, *args, **kwargs):
                    if path == roots["B"].joinpath(*APP_INFO.split("/")):
                        if bad == "pin":
                            raise ValueError("SHA pin mismatch")
                        return b"bad company\nwrong product\n"
                    return read(path, *args, **kwargs)

                with patch("collect_existing_copy.playersettings_product") as parser:
                    with self.assertRaises(ValueError):
                        observe_inputs(roots, physical, pins, read=broken_read, parse=parser)
                    parser.assert_not_called()
        calls.clear()
        self.assertEqual(observe_inputs(roots, physical, pins, read=read,
                                        parse=lambda b: "FictionalOld" + b.decode()),
                         {"A": "FictionalOldA", "B": "FictionalOldB"})
        self.assertEqual(calls, list(BASE_FILES + OWNED_EDIT_FILES) * 2)
        with self.assertRaisesRegex(ValueError, "PlayerSettings"):
            observe_inputs(roots, physical, pins, read=read, parse=lambda _b: "Other")


if __name__ == "__main__":
    unittest.main()
