"""Negative and positive checks for the pure exclusive-path model."""
from contextlib import contextmanager
from dataclasses import replace
import unittest

from held_path_probe import (DATA, FILE_NAME, ROOT_PATH, Entry, ExistingPath, MemoryBackend,
                            require_preexisting_refusal, run_contract)

RUN = "b" * 32
LEAF = ROOT_PATH + ("path-only-" + RUN, FILE_NAME)


class ProbeTests(unittest.TestCase):
    def assert_no_write(self, fake):
        self.assertNotIn("write", [action for action, _ in fake.actions])

    def test_exact_bytes_reread_on_same_handle_and_existing_names_refused(self):
        fake = MemoryBackend()
        report = run_contract(fake, RUN)
        self.assertEqual(report["mode"], "synthetic-memory-model-only")
        self.assertFalse(report["launchable"])
        self.assertEqual(fake.objects[LEAF].contents, DATA)
        self.assertTrue(fake.last_write_handle.closed)
        self.assertEqual([action for action, _ in fake.actions],
                         ["new-directory", "refused-existing", "new-file", "write",
                          "read-on-write-handle", "refused-existing", "read-on-fresh-handle"])

    def test_preexisting_run_refuses_before_writing(self):
        fake = MemoryBackend()
        with fake.hold_test_root() as root:
            with fake.new_directory(root, "path-only-" + RUN):
                pass
        with self.assertRaises(ExistingPath):
            run_contract(fake, RUN)
        self.assert_no_write(fake)
        self.assertNotIn(LEAF, fake.objects)

    def test_preexisting_payload_refuses_without_overwrite(self):
        class ExistingPayload(MemoryBackend):
            def new_directory(self, parent, name):
                result = super().new_directory(parent, name)
                directory = self.objects[LEAF[:-1]]
                if LEAF not in self.objects:
                    self.objects[LEAF] = Entry(replace(directory.identity, components=LEAF,
                                                       serial=83, directory=False), b"already present")
                return result

        fake = ExistingPayload()
        with self.assertRaises(ExistingPath):
            run_contract(fake, RUN)
        self.assert_no_write(fake)
        self.assertEqual(fake.objects[LEAF].contents, b"already present")

    def test_wrong_volume_rejected_before_writing(self):
        class WrongVolume(MemoryBackend):
            def new_directory(self, parent, name):
                result = super().new_directory(parent, name)
                entry = self.objects[LEAF[:-1]]
                entry.identity = replace(entry.identity, volume="different")
                return result

        fake = WrongVolume()
        with self.assertRaisesRegex(ValueError, "escaped"):
            run_contract(fake, RUN)
        self.assert_no_write(fake)

    def test_ancestor_identity_change_rejected_before_writing(self):
        class MovedAncestor(MemoryBackend):
            def new_file(self, parent, name):
                result = super().new_file(parent, name)
                root = self.objects[ROOT_PATH]
                root.identity = replace(root.identity, serial=99)
                return result

        fake = MovedAncestor()
        with self.assertRaisesRegex(ValueError, "Held identity changed"):
            run_contract(fake, RUN)
        self.assert_no_write(fake)

    def test_unavailable_contract_aborts_without_retry(self):
        class RedirectRefusal(MemoryBackend):
            calls = 0

            def new_directory(self, parent, name):
                self.calls += 1
                raise OSError("redirect refused")

        fake = RedirectRefusal()
        with self.assertRaisesRegex(OSError, "redirect refused"):
            run_contract(fake, RUN)
        self.assertEqual(fake.calls, 1)
        self.assert_no_write(fake)

    def test_context_cannot_suppress_an_accepted_create(self):
        @contextmanager
        def suppress_body_errors():
            try:
                yield object()
            except ValueError:
                pass

        with self.assertRaisesRegex(ValueError, "unexpectedly accepted"):
            require_preexisting_refusal(suppress_body_errors)

    def test_existing_error_after_entry_is_not_refusal(self):
        @contextmanager
        def late_existing_error():
            yield object()
            raise ExistingPath("already exists")

        with self.assertRaisesRegex(ValueError, "only after entry") as result:
            require_preexisting_refusal(late_existing_error)
        self.assertNotIsInstance(result.exception, ExistingPath)

    def test_readback_mismatch_does_not_report_completion(self):
        class StaleRead(MemoryBackend):
            def read_at_start(self, file_handle):
                self.identify(file_handle)
                return b"different"

        with self.assertRaisesRegex(ValueError, "differ on the write handle"):
            run_contract(StaleRead(), RUN)


if __name__ == "__main__":
    unittest.main()
