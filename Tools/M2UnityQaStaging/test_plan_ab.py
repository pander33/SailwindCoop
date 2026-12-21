"""Pure checks: no game files, temporary files, or host processes involved."""
import copy
import json
import os
from pathlib import Path, PureWindowsPath
import stat
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch
from uuid import UUID

import plan_ab as planner

from plan_ab import (HARNESS_PINS, REQUIRED, STOCK_MANAGED_SHA, approved_inventory,
                     check_nodes, lexical_overlaps, relative, require_lexically_disjoint, unique_object)


def fixture():
    files = {group: dict.fromkeys(paths, "A" * 64) for group, paths in REQUIRED.items()}
    files["harness"].update(HARNESS_PINS)
    files["game"]["Sailwind_Data/Managed/Assembly-CSharp.dll"] = STOCK_MANAGED_SHA
    return {"sourceCommit": "a" * 40, "run": "b" * 32,
            "ports": {"server": 55001, "A": 55002, "B": 55003}, "files": files}


from windows_paths import (PhysicalPath, StandardInfo, below, clean_absent_tail, parse_final_path,
                           physical_overlap, projected_path, require_single_named_leaf)


class DryTests(unittest.TestCase):
    def test_exact_pins(self):
        plan = fixture()
        self.assertEqual(approved_inventory(plan), plan["files"])

    def test_relative_paths(self):
        self.assertEqual(relative("Sailwind_Data/a b"), ("Sailwind_Data", "a b"))
        for path in ("../x", "/x", "x//y", r"x\y", "x/NUL.txt", "x/s. ", "x:a", "x/s."):
            with self.subTest(path=path):
                with self.assertRaises(ValueError):
                    relative(path)

    def test_refuses_aliases_and_wrong_pins(self):
        for key, path, sha in (
            ("game", "sailwind.exe", "C" * 64),
            ("game", "BepInEx/plugins/other.dll", "C" * 64),
            ("harness", "M2-FinalServerSupervisor.ps1", "C" * 64),
            ("game", "Sailwind_Data/Managed/Assembly-CSharp.dll", "C" * 64),
            ("devconsole", "AnotherPlugin.dll", "C" * 64),
        ):
            with self.subTest(path=path):
                plan = copy.deepcopy(fixture())
                plan["files"][key][path] = sha
                with self.assertRaises(ValueError):
                    approved_inventory(plan)

    def test_refuses_collision_and_empty_run(self):
        plan = fixture()
        plan["ports"]["B"] = plan["ports"]["A"]
        with self.assertRaises(ValueError):
            approved_inventory(plan)
        plan = fixture()
        plan["run"] = "0" * 32
        with self.assertRaises(ValueError):
            approved_inventory(plan)

    def test_refuses_existing_target_and_reparse_ancestors(self):
        target = Path("C:/QA/fresh")
        normal = SimpleNamespace(st_mode=stat.S_IFDIR, st_file_attributes=0)
        alias = SimpleNamespace(st_mode=stat.S_IFDIR, st_file_attributes=stat.FILE_ATTRIBUTE_REPARSE_POINT)

        def absent(path):
            if path == target:
                raise FileNotFoundError()
            return normal

        with patch.object(Path, "lstat", autospec=True, side_effect=absent):
            check_nodes(target, True, allow_absent=True)
        with patch.object(Path, "lstat", autospec=True, return_value=normal):
            with self.assertRaisesRegex(ValueError, "already exists"):
                check_nodes(target, True, allow_absent=True)

        def aliased(path):
            return alias if path == target.parent else absent(path)

        with patch.object(Path, "lstat", autospec=True, side_effect=aliased):
            with self.assertRaisesRegex(ValueError, "Reparse"):
                check_nodes(target, True, allow_absent=True)

    def test_overlap_screen_is_lexical_only(self):
        full = PureWindowsPath("C:/QA/Example Folder")
        self.assertTrue(lexical_overlaps(full, PureWindowsPath("c:/qa/example folder/A")))
        self.assertFalse(lexical_overlaps(full, PureWindowsPath("c:/qa/EXAMPL~1/A")))

    def test_rejects_nested_source_roots(self):
        pack, child, other = (PureWindowsPath(p) for p in
                              ("C:/QA/Game", "c:/qa/game/bin", "C:/QA/Server"))
        require_lexically_disjoint([pack, other], "source roots")
        with self.assertRaisesRegex(ValueError, "overlapping source roots"):
            require_lexically_disjoint([pack, other, child], "source roots")

    def test_volume_guid_paths_and_physical_identity(self):
        volume, old_path = parse_final_path(
            r"\\?\Volume{d056709f-6f67-4c36-ab94-19266c76e68c}\Launcher\Temp")
        old = PhysicalPath(volume, old_path, (6, b"old-id"))
        alias = PhysicalPath(volume, ("short",), (6, b"old-id"))
        other = PhysicalPath(volume, ("short",), (6, b"other-id"), ("short",))
        self.assertTrue(physical_overlap(old, alias))
        self.assertFalse(physical_overlap(old, other))
        with self.assertRaises(ValueError):
            parse_final_path(r"\\?\UNC\server\share\Temp")

    def test_projected_path_keeps_every_absent_component(self):
        volume, parts = parse_final_path(
            r"\\?\Volume{d056709f-6f67-4c36-ab94-19266c76e68c}\Launcher\Temp")
        anchor = PhysicalPath(volume, parts, (6, b"root"))
        root = Path("C:/QA")
        target = root / "Absent1" / "Absent2"
        normal = SimpleNamespace(st_mode=stat.S_IFDIR, st_file_attributes=0)

        def lookup(path):
            if path in (target, target.parent):
                raise FileNotFoundError()
            return normal

        with patch.object(Path, "lstat", autospec=True, side_effect=lookup):
            actual = projected_path(target, check_nodes, resolve=lambda *_: anchor)
        self.assertEqual(actual.absent, ("absent1", "absent2"))
        self.assertTrue(below(actual, anchor))
        self.assertEqual(actual.parts, parts + ("absent1", "absent2"))
        with self.assertRaises(ValueError):
            clean_absent_tail(iter(("folder", "Path~1")))

    def exercise_main(self, *, overlap=False, changed=False):
        root = PureWindowsPath("C:/Inputs")
        profile = "C:/Users/Example"
        temp = "C:/Temp"
        low = profile + "/AppData/LocalLow"
        manifest = root / "inventory.json"
        argv = ["plan_ab", "--inventory", str(manifest), "--inventory-sha", "C" * 64,
                "--launcher-temp", temp]
        for group in REQUIRED:
            argv += ["--" + group, str(root / group)]
        volume = UUID("d056709f-6f67-4c36-ab94-19266c76e68c")
        observed_manifest = 0

        def observe(path, *_):
            nonlocal observed_manifest
            parts = tuple(p.casefold() for p in path.parts[1:])
            if path == manifest:
                observed_manifest += 1
                if overlap:
                    parts = ("users", "example", "appdata", "locallow", "unsafe.json")
                elif changed and observed_manifest > 1:
                    parts = ("inputs", "another-file.json")
            return PhysicalPath(volume, parts, (7, str(parts).encode("ascii")))

        with (patch.dict(os.environ, {"TEMP": temp, "TMP": temp, "USERPROFILE": profile}),
              patch.object(planner.os, "name", "nt"),
              patch("sys.argv", argv),
              patch.object(planner, "win_path", side_effect=PureWindowsPath),
              patch.object(planner, "current_windows_profile", return_value=profile),
              patch.object(planner, "local_low_path", return_value=low),
              patch.object(planner, "check_nodes"),
              patch.object(planner, "observe_existing_or_projected_directory", side_effect=observe),
              patch.object(planner, "get_existing", side_effect=observe),
              patch.object(planner, "game_inventory") as game,
              patch.object(planner, "read_checked", return_value=json.dumps(fixture()).encode()) as read):
            expected = "intersects disposable fixture namespace" if overlap else "changed since before"
            with self.assertRaisesRegex(ValueError, expected):
                planner.main()
            game.assert_not_called()
            if overlap:
                read.assert_not_called()
            else:
                read.assert_called_once()
                self.assertEqual(read.call_args.kwargs["pinned_identity"].parts, ("inputs", "inventory.json"))

    def test_physically_protected_inventory_is_never_read(self):
        self.exercise_main(overlap=True)

    def test_changed_observation_stops_before_payload_hashes(self):
        self.exercise_main(changed=True)

    def test_different_open_handle_does_not_read_inventory_bytes(self):
        path = MagicMock()
        stream = MagicMock()
        path.open.return_value.__enter__.return_value = stream
        volume, parts = parse_final_path(r"\\?\Volume{d056709f-6f67-4c36-ab94-19266c76e68c}\input.json")
        before = PhysicalPath(volume, parts, (2, b"before"))
        different = PhysicalPath(volume, parts, (2, b"different"))
        with (patch.object(planner, "check_nodes"),
              patch.object(planner, "observe_open_file", return_value=different)):
            with self.assertRaisesRegex(ValueError, "not the prechecked physical file"):
                planner.read_checked(path, "D" * 64, limit=100, pinned_identity=before)
        stream.read.assert_not_called()

    def test_standard_info_requires_exactly_one_live_link_on_file_handles(self):
        require_single_named_leaf(StandardInfo(0, 0, 1, 0, 0), "single")
        for links, deleted, is_directory in ((0, 0, 0), (2, 0, 0), (1, 1, 0), (1, 0, 1)):
            with self.subTest(links=links, deleted=deleted, is_directory=is_directory):
                with self.assertRaisesRegex(ValueError, "unstable links"):
                    require_single_named_leaf(StandardInfo(0, 0, links, deleted, is_directory), "blocked")

    def test_multilink_artifact_never_reads_bytes(self):
        path = MagicMock()
        stream = MagicMock()
        path.open.return_value.__enter__.return_value = stream
        volume = UUID("d056709f-6f67-4c36-ab94-19266c76e68c")
        root = PhysicalPath(volume, ("approved",), (1, b"root"))

        def check_actual(*_):
            require_single_named_leaf(StandardInfo(0, 0, 2, 0, 0), "blocked")

        with (patch.object(planner, "check_nodes"),
              patch.object(planner, "observe_open_file", side_effect=check_actual)):
            with self.assertRaisesRegex(ValueError, "multiple"):
                planner.read_checked(path, "D" * 64, pinned_root=root, pinned_tail=("test.dll",))
        stream.read.assert_not_called()

    def test_artifact_must_remain_under_the_exact_canonical_root(self):
        path = MagicMock()
        stream = MagicMock()
        path.open.return_value.__enter__.return_value = stream
        volume = UUID("d056709f-6f67-4c36-ab94-19266c76e68c")
        root = PhysicalPath(volume, ("approved",), (1, b"root"))
        outside = PhysicalPath(volume, ("elsewhere", "test.dll"), (1, b"file"))
        with (patch.object(planner, "check_nodes"),
              patch.object(planner, "observe_open_file", return_value=outside)):
            with self.assertRaisesRegex(ValueError, "not under the exact prechecked input root"):
                planner.read_checked(path, "D" * 64, pinned_root=root, pinned_tail=("test.dll",))
        stream.read.assert_not_called()

    def test_changed_link_count_on_same_read_handle_fails_after_read(self):
        path = MagicMock()
        stream = MagicMock()
        stream.read.return_value = b"input"
        path.open.return_value.__enter__.return_value = stream
        stamp = SimpleNamespace(st_dev=1, st_ino=2, st_mode=stat.S_IFREG, st_size=5, st_mtime_ns=3)
        path.lstat.return_value = stamp
        volume = UUID("d056709f-6f67-4c36-ab94-19266c76e68c")
        pin = PhysicalPath(volume, ("approved", "inventory.json"), (1, b"file"))
        with (patch.object(planner, "check_nodes"), patch.object(planner.os, "fstat", return_value=stamp),
              patch.object(planner, "observe_open_file", side_effect=[pin, ValueError("unsuitable link count")]) as check):
            with self.assertRaisesRegex(ValueError, "unsuitable link count"):
                planner.read_checked(path, "D" * 64, limit=100, pinned_identity=pin)
            self.assertEqual(check.call_count, 2)
        stream.read.assert_called_once_with(101)

    def test_rejects_duplicate_json_key(self):
        with self.assertRaises(ValueError):
            unique_object([("run", "a"), ("run", "b")])


if __name__ == "__main__":
    unittest.main()
