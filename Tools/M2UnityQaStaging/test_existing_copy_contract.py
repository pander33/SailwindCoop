"""All observations are synthetic and never access a game or the filesystem."""
from dataclasses import replace
from pathlib import PureWindowsPath
import unittest
from uuid import UUID

from existing_copy_contract import (
    APPROVED_SOURCE, APP_INFO, BASE_FILES, COMPANY, LOADER_CORE, LOADER_PLUGINS,
    OWNED_EDIT_FILES, PRIVATE_DLL, ClientPlan, CopyPin, LocalPins, RunPlan, Scope,
    expected_product, validate_plan as check_plan,
)
from windows_paths import PhysicalPath

RUN = "9" * 32
BASE_VOLUME = UUID("f33c73d2-8d08-4eff-8d27-ed633bdca913")
PRIVATE_SHA = "e" * 64
COPY_PARENT = PureWindowsPath("D:/SyntheticFixtures")
COPY_VOLUME = UUID("99999999-9999-9999-9999-999999999999")
COPY_VOLUME_SERIAL = 7
COPY_IDS = {"A": b"A" * 16, "B": b"B" * 16}
ORIGINAL_ASSETS = {tag: {path: c * 64 for path in OWNED_EDIT_FILES}
                   for tag, c in zip("AB", "12")}
BASE_PINS = {path: "3" * 64 for path in BASE_FILES}
LOADER = {path: "4" * 64 for path in LOADER_CORE + LOADER_PLUGINS}


def native_root(tag):
    return scope(COPY_PARENT / ("client" + tag), COPY_VOLUME, (COPY_VOLUME_SERIAL, COPY_IDS[tag]))


def pins():
    return LocalPins(tuple(CopyPin(tag, native_root(tag), "MockOld" + tag,
                                  tuple((BASE_PINS | ORIGINAL_ASSETS[tag]).items()))
                           for tag in "AB"), tuple(LOADER.items()))


def validate_plan(plan):
    return check_plan(plan, pins())


def scope(path, volume, serial, *, absent=()):
    path = PureWindowsPath(path)
    return Scope(path, PhysicalPath(volume, tuple(p.casefold() for p in path.parts[1:]), serial, absent))


def child(parent, *tail, present=False, marker=b"present"):
    tail_lower = tuple(component.casefold() for component in tail)
    return scope(parent.spelling.joinpath(*tail), parent.physical.volume,
                 (5, marker) if present else parent.physical.anchor_id,
                 absent=() if present else parent.physical.absent + tail_lower)


def fixture(namespace_exists=False):
    temp = scope("C:/QA/Temp", BASE_VOLUME, (5, b"temp"))
    profile = scope("C:/MockProfile", BASE_VOLUME, (5, b"profile"))
    low = child(profile, "AppData", "LocalLow", present=True, marker=b"low")
    company = child(low, COMPANY, present=True, marker=b"company")
    namespace = child(temp, "SailwindCoop.ExistingCopyQA", present=namespace_exists, marker=b"ns")
    run_root = child(namespace, RUN)
    clients = []
    for tag in "AB":
        native = native_root(tag)
        load = child(run_root, "client" + tag, "BepInEx")
        old = "MockOld" + tag
        new = expected_product(RUN, tag)
        clients.append(ClientPlan(
            tag=tag, native=native, observed_company=COMPANY, observed_player_settings_product=old,
            observed_app_info_product=old,
            observed_native_pins=tuple((BASE_PINS | ORIGINAL_ASSETS[tag]).items()),
            backup_and_restore_pins=tuple(ORIGINAL_ASSETS[tag].items()), planned_edits=OWNED_EDIT_FILES,
            planned_company=COMPANY, planned_product=new, clean_loader=load, clean_config=child(load, "config"),
            new_save=child(company, new), previous_save=child(company, old, present=True,
                                                                  marker=tag.encode("ascii")),
            planned_loader_pins=tuple((LOADER | {PRIVATE_DLL: PRIVATE_SHA}).items()),
            console_bind_address="127.0.0.1", loopback_console_port=55002 if tag == "A" else 55003,
            prospective_playerprefs_present=False,
        ))
    return RunPlan(
        source_commit=APPROVED_SOURCE, run=RUN, launcher_temp=temp, environment_temp=temp,
        windows_user_profile=profile, windows_local_low=low, windows_company_root=company, run_namespace=namespace, new_run_root=run_root,
        new_server_state=child(run_root, "server", "world"), private_client_sha=PRIVATE_SHA,
        private_nonpackable_build=True, default_loader_fallback=False, native_save_redirect=False,
        steam=False, lan_discovery=False, downloads_or_updates=False, listen_address="127.0.0.1",
        server_port=55001, ordinary_signed_join=True, skip_disk_stage_for_local_host=False,
        local_embedded_owner=False, clients=tuple(clients),
    )


def alter_a(plan, **change):
    return replace(plan, clients=(replace(plan.clients[0], **change), plan.clients[1]))


class ExistingCopyTests(unittest.TestCase):
    def test_pure_contract_never_acts_or_authorizes_launch(self):
        validated = validate_plan(fixture())
        self.assertEqual(validated["mode"], "pure-existing-copy-plan")
        self.assertFalse(validated["applied"])
        self.assertFalse(validated["launchable"])

    def test_binds_run_to_real_or_projected_namespace_anchor(self):
        for exists in (False, True):
            p = fixture(namespace_exists=exists)
            with self.subTest(namespace_exists=exists):
                self.assertFalse(validate_plan(p)["launchable"])
                run = p.new_run_root
                wrong = replace(run, physical=replace(run.physical, anchor_id=(5, b"wrong")))
                with self.assertRaisesRegex(ValueError, "anchor"):
                    validate_plan(replace(p, new_run_root=wrong))
                wrong_ns = child(p.launcher_temp, "Unrelated", present=exists)
                with self.assertRaisesRegex(ValueError, "private namespace"):
                    validate_plan(replace(p, run_namespace=wrong_ns))
        p = fixture(namespace_exists=True)
        wrong = replace(p.new_run_root, physical=replace(p.new_run_root.physical,
                         absent=("sailwindcoop.existingcopyqa", RUN)))
        with self.assertRaisesRegex(ValueError, "direct child"):
            validate_plan(replace(p, new_run_root=wrong))

    def test_local_pin_inventory_cannot_be_substituted_by_live_plan(self):
        p = fixture()
        local = pins()
        wrong = replace(local, loader_pins=local.loader_pins[:-1])
        with self.assertRaisesRegex(ValueError, "approved loader"):
            check_plan(p, wrong)

    def test_refuses_real_product_or_old_profile_reuse(self):
        p = fixture()
        cases = (
            {"observed_player_settings_product": "Sailwind"},
            {"observed_app_info_product": "MockOldB"},
            {"planned_product": "MockOldA"},
            {"planned_product": p.clients[1].planned_product},
            {"new_save": p.clients[0].previous_save},
            {"prospective_playerprefs_present": True},
        )
        for change in cases:
            with self.subTest(change=tuple(change)):
                with self.assertRaises(ValueError):
                    validate_plan(alter_a(p, **change))

    def test_refuses_moved_copy_even_at_identical_printed_spelling(self):
        p = fixture()
        old = p.clients[0].native
        changed = replace(old, physical=replace(old.physical, anchor_id=(COPY_VOLUME_SERIAL, b"other")))
        with self.assertRaisesRegex(ValueError, "physical directory identity"):
            validate_plan(alter_a(p, native=changed))

    def test_refuses_extra_or_changed_backup_and_native_pins(self):
        p = fixture()
        c = p.clients[0]
        bad = ((APP_INFO, "a" * 64), (OWNED_EDIT_FILES[0], ORIGINAL_ASSETS["A"][OWNED_EDIT_FILES[0]]))
        cases = (
            {"backup_and_restore_pins": bad},
            {"planned_edits": OWNED_EDIT_FILES + ("some-other-config",)},
            {"observed_native_pins": c.observed_native_pins + (("sailwind.exe", "c" * 64),)},
        )
        for change in cases:
            with self.subTest(change=tuple(change)):
                with self.assertRaises(ValueError):
                    validate_plan(alter_a(p, **change))

    def test_refuses_kemy_or_unpinned_executable_in_clean_loader(self):
        p = fixture()
        for path in ("plugins/KemyFurniture/KemyFurniture.dll", "patchers/Unknown.dll",
                     "plugins/SailwindCoopDevConsole/sailwindcoopdevconsole.dll"):
            with self.subTest(path=path):
                bad = p.clients[0].planned_loader_pins + ((path, "a" * 64),)
                with self.assertRaisesRegex(ValueError, "clean loader"):
                    validate_plan(alter_a(p, planned_loader_pins=bad))

    def test_refuses_external_console_and_stale_loader(self):
        p = fixture()
        c = p.clients[0]
        with self.assertRaisesRegex(ValueError, "loopback"):
            validate_plan(alter_a(p, console_bind_address="0.0.0.0"))
        with self.assertRaisesRegex(ValueError, "presence"):
            validate_plan(alter_a(p, clean_loader=replace(c.clean_loader,
                          physical=replace(c.clean_loader.physical, absent=()))))
        wrong = replace(c.clean_config, physical=replace(c.clean_config.physical, anchor_id=(5, b"alias")))
        with self.assertRaisesRegex(ValueError, "anchor changed"):
            validate_plan(alter_a(p, clean_config=wrong))

    def test_refuses_steam_other_binding_and_owner_fallbacks(self):
        p = fixture()
        cases = (
            {"steam": True}, {"lan_discovery": True}, {"downloads_or_updates": True},
            {"default_loader_fallback": True}, {"native_save_redirect": True},
            {"listen_address": "::1"}, {"skip_disk_stage_for_local_host": True},
            {"local_embedded_owner": True}, {"ordinary_signed_join": False},
            {"private_nonpackable_build": False}, {"server_port": p.clients[0].loopback_console_port},
        )
        for change in cases:
            with self.subTest(change=tuple(change)):
                with self.assertRaises(ValueError):
                    validate_plan(replace(p, **change))

    def test_refuses_wrong_temp_or_redirected_locallow(self):
        p = fixture()
        temp = scope("C:/DifferentTemp", BASE_VOLUME, (5, b"other"))
        with self.assertRaisesRegex(ValueError, "TEMP"):
            validate_plan(replace(p, environment_temp=temp))
        low = scope("D:/Elsewhere", COPY_VOLUME, (5, b"other"))
        with self.assertRaisesRegex(ValueError, "LocalLow"):
            validate_plan(replace(p, windows_local_low=low))


if __name__ == "__main__":
    unittest.main()
