"""Pure plan contract for a separate, still non-launchable existing-copy QA lane."""
from dataclasses import dataclass
from pathlib import PureWindowsPath
import re
from uuid import UUID

from windows_paths import PhysicalPath, below, physical_overlap

APPROVED_SOURCE = "f094a377ed6c1fc5b29135067cfdeb1833cc8b40"
COMPANY = "Raw Lion Workshop"
MANAGERS = "Sailwind_Data/globalgamemanagers"
APP_INFO = "Sailwind_Data/app.info"
OWNED_EDIT_FILES = (MANAGERS, APP_INFO)
BASE_FILES = (
    "Sailwind.exe",
    "UnityPlayer.dll",
    "winhttp.dll",
    "Sailwind_Data/Managed/Assembly-CSharp.dll",
)
LOADER_CORE = (
    "core/0Harmony.dll",
    "core/0Harmony20.dll",
    "core/BepInEx.dll",
    "core/BepInEx.Harmony.dll",
    "core/BepInEx.Preloader.dll",
    "core/HarmonyXInterop.dll",
    "core/Mono.Cecil.dll",
    "core/Mono.Cecil.Mdb.dll",
    "core/Mono.Cecil.Pdb.dll",
    "core/Mono.Cecil.Rocks.dll",
    "core/MonoMod.RuntimeDetour.dll",
    "core/MonoMod.Utils.dll",
)
LOADER_PLUGINS = (
    "plugins/SailwindCoop/LiteNetLib.dll",
    "plugins/SailwindCoopDevConsole/SailwindCoopDevConsole.dll",
)
PRIVATE_DLL = "plugins/SailwindCoop/SailwindCoop.dll"
SHA = re.compile(r"[0-9a-f]{64}")


@dataclass(frozen=True)
class Scope:
    # The future independently reviewed collector must bind these two views
    # to the same actual Path/GetFinalPathNameByHandle evidence.
    spelling: PureWindowsPath
    physical: PhysicalPath


@dataclass(frozen=True)
class CopyPin:
    tag: str
    native: Scope
    original_product: str
    native_pins: tuple[tuple[str, str], ...]


@dataclass(frozen=True)
class LocalPins:
    # Must come from a separately approved private receipt, not the live plan.
    copies: tuple[CopyPin, ...]
    loader_pins: tuple[tuple[str, str], ...]


@dataclass(frozen=True)
class ClientPlan:
    tag: str
    native: Scope
    observed_company: str
    observed_player_settings_product: str
    observed_app_info_product: str
    observed_native_pins: tuple[tuple[str, str], ...]
    backup_and_restore_pins: tuple[tuple[str, str], ...]
    planned_edits: tuple[str, ...]
    planned_company: str
    planned_product: str
    clean_loader: Scope
    clean_config: Scope
    new_save: Scope
    previous_save: Scope
    planned_loader_pins: tuple[tuple[str, str], ...]
    console_bind_address: str
    loopback_console_port: int
    prospective_playerprefs_present: bool


@dataclass(frozen=True)
class RunPlan:
    source_commit: str
    run: str
    launcher_temp: Scope
    environment_temp: Scope
    windows_user_profile: Scope
    windows_local_low: Scope
    windows_company_root: Scope
    run_namespace: Scope
    new_run_root: Scope
    new_server_state: Scope
    private_client_sha: str
    private_nonpackable_build: bool
    default_loader_fallback: bool
    native_save_redirect: bool
    steam: bool
    lan_discovery: bool
    downloads_or_updates: bool
    listen_address: str
    server_port: int
    ordinary_signed_join: bool
    skip_disk_stage_for_local_host: bool
    local_embedded_owner: bool
    clients: tuple[ClientPlan, ...]


def expected_product(run, tag):
    return f"SailwindCoopExistingCopyQA_{run}_{tag}"


def pin_map(pairs, label):
    values = {}
    seen = set()
    for path, digest in pairs:
        if path.casefold() in seen or not isinstance(digest, str) or not SHA.fullmatch(digest):
            raise ValueError(f"{label}: case-colliding name or malformed SHA")
        seen.add(path.casefold())
        values[path] = digest
    return values


def exact_inventory(pairs, paths, label):
    values = pin_map(pairs, label)
    if values.keys() != set(paths):
        raise ValueError(f"{label}: paths differ from the approved list")
    return values


def matched_pins(pairs, expected, label):
    if pin_map(pairs, label) != expected:
        raise ValueError(f"{label}: paths or digests differ from the approved list")


def require_existing_root(scope, label):
    physical = scope.physical
    if (not scope.spelling.is_absolute() or not re.fullmatch(r"[a-zA-Z]:", scope.spelling.drive) or
            ".." in scope.spelling.parts or physical.absent or
            not physical.parts or not physical.anchor_id[1]):
        raise ValueError(f"{label}: expected an observed existing fixed-volume root")


def exact_child(scope, parent, tail, *, absent, label):
    expected_spelling = parent.spelling.joinpath(*tail)
    expected_parts = parent.physical.parts + tuple(p.casefold() for p in tail)
    readback = scope.physical
    if (scope.spelling != expected_spelling or not below(readback, parent.physical) or
            readback.parts != expected_parts or bool(readback.absent) != absent or
            (absent and expected_parts[-len(readback.absent):] != readback.absent)):
        raise ValueError(f"{label}: path, canonical ancestry or presence mismatch")
    if (parent.physical.absent and (readback.absent !=
            parent.physical.absent + tuple(part.casefold() for part in tail) or
            readback.anchor_id != parent.physical.anchor_id)):
        raise ValueError(f"{label}: absent parent projection or anchor changed")


def validate_copy(plan: ClientPlan, root: RunPlan, pin: CopyPin, loader):
    tag = plan.tag
    native_name = "client" + tag
    old_product = pin.original_product
    if (not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}", old_product) or
            old_product.casefold() in {"sailwind", expected_product(root.run, tag).casefold()}):
        raise ValueError("Invalid previous disposable product in the local receipt")
    require_existing_root(pin.native, "approved copy")
    require_existing_root(plan.native, "copy")
    if plan.native != pin.native:
        raise ValueError("Unexpected audited copy path or physical directory identity")
    native_pins = exact_inventory(pin.native_pins, BASE_FILES + OWNED_EDIT_FILES, "approved native pins")
    original_assets = {path: native_pins[path] for path in OWNED_EDIT_FILES}
    if (plan.observed_company != COMPANY or plan.observed_player_settings_product != old_product or
            plan.observed_app_info_product != old_product):
        raise ValueError("Both original product observations and company must agree")
    matched_pins(plan.observed_native_pins, native_pins, "immutable native pins")
    matched_pins(plan.backup_and_restore_pins, original_assets, "backup/rollback byte pins")
    if plan.planned_edits != OWNED_EDIT_FILES:
        raise ValueError("Only globalgamemanagers and app.info are eligible for future edits")
    if plan.console_bind_address != "127.0.0.1" or plan.prospective_playerprefs_present is not False:
        raise ValueError("A console is not IPv4 loopback or the prospective native preferences already exist")
    new_product = expected_product(root.run, tag)
    if plan.planned_company != COMPANY or plan.planned_product != new_product:
        raise ValueError("Future copied product is not the unique product for this run and client")
    exact_child(plan.previous_save, root.windows_company_root, (old_product,), absent=False,
                label="previous disposable save")
    exact_child(plan.new_save, root.windows_company_root, (new_product,), absent=True,
                label="new native save")
    if (plan.new_save.physical.absent != (new_product.casefold(),) or
            plan.new_save.physical.anchor_id != root.windows_company_root.physical.anchor_id):
        raise ValueError("New save is not an absent leaf beneath the observed company directory")
    exact_child(plan.clean_loader, root.new_run_root, (native_name, "BepInEx"), absent=True,
                label="external loader")
    exact_child(plan.clean_config, plan.clean_loader, ("config",), absent=True,
                label="external config")
    matched_pins(plan.planned_loader_pins,
                 loader | {PRIVATE_DLL: root.private_client_sha},
                 "clean loader executable inventory")


def validate_plan(plan: RunPlan, local: LocalPins):
    if (plan.source_commit != APPROVED_SOURCE or not re.fullmatch(r"[a-f0-9]{32}", plan.run) or
            int(plan.run, 16) == 0):
        raise ValueError("Unexpected source or run")
    if not SHA.fullmatch(plan.private_client_sha) or plan.private_nonpackable_build is not True:
        raise ValueError("The prospective private client must be separately pinned and nonpackable")
    if (any(value is not False for value in (plan.default_loader_fallback, plan.native_save_redirect,
                                             plan.steam, plan.lan_discovery, plan.downloads_or_updates,
                                             plan.skip_disk_stage_for_local_host, plan.local_embedded_owner)) or
            plan.listen_address != "127.0.0.1" or plan.ordinary_signed_join is not True):
        raise ValueError("Only the ordinary signed private IPv4 loopback path is permitted")
    if tuple(c.tag for c in plan.clients) != ("A", "B"):
        raise ValueError("Exactly two defined clients A/B are required")
    if tuple(c.tag for c in local.copies) != ("A", "B"):
        raise ValueError("Expected A/B pins in the independent local receipt")
    originals = {c.original_product.casefold() for c in local.copies}
    if len(originals) != 2 or originals & {expected_product(plan.run, tag).casefold() for tag in "AB"}:
        raise ValueError("Previous and fresh native products must be pairwise distinct")
    loader = exact_inventory(local.loader_pins, LOADER_CORE + LOADER_PLUGINS, "approved loader pins")
    ports = (plan.server_port, *(c.loopback_console_port for c in plan.clients))
    if len(set(ports)) != 3 or any(type(p) is not int or not 49152 <= p <= 65535 for p in ports):
        raise ValueError("Private server and two consoles need three distinct ports")
    require_existing_root(plan.launcher_temp, "launcher TEMP")
    require_existing_root(plan.environment_temp, "observed Windows TEMP")
    if plan.launcher_temp != plan.environment_temp:
        raise ValueError("Effective launcher .NET TEMP is not the observed Windows TEMP")
    require_existing_root(plan.windows_user_profile, "Windows user profile")
    require_existing_root(plan.windows_local_low, "Windows LocalLow")
    exact_child(plan.windows_local_low, plan.windows_user_profile, ("AppData", "LocalLow"),
                absent=False, label="Windows LocalLow")
    require_existing_root(plan.windows_company_root, "Windows game company root")
    exact_child(plan.windows_company_root, plan.windows_local_low, (COMPANY,), absent=False,
                label="Windows game company root")
    if physical_overlap(plan.launcher_temp.physical, plan.windows_local_low.physical):
        raise ValueError("Loader/server scope overlaps Windows LocalLow")
    namespace = "SailwindCoop.ExistingCopyQA"
    namespace_absent = bool(plan.run_namespace.physical.absent)
    exact_child(plan.run_namespace, plan.launcher_temp, (namespace,),
                absent=namespace_absent, label="private namespace")
    if namespace_absent:
        if (plan.run_namespace.physical.absent != (namespace.casefold(),) or
                plan.run_namespace.physical.anchor_id != plan.launcher_temp.physical.anchor_id):
            raise ValueError("Private namespace projection or TEMP anchor changed")
    else:
        require_existing_root(plan.run_namespace, "private namespace")
    exact_child(plan.new_run_root, plan.run_namespace, (plan.run,), absent=True, label="private run")
    if (plan.new_run_root.physical.absent != plan.run_namespace.physical.absent + (plan.run,) or
            plan.new_run_root.physical.anchor_id != plan.run_namespace.physical.anchor_id):
        raise ValueError("Private run is not an absent direct child of the namespace anchor")
    exact_child(plan.new_server_state, plan.new_run_root, ("server", "world"),
                absent=True, label="server world")
    for client, pin in zip(plan.clients, local.copies):
        validate_copy(client, plan, pin, loader)
        if any(physical_overlap(client.native.physical, forbidden.physical)
               for forbidden in (plan.new_run_root, plan.windows_local_low)):
            raise ValueError("Native copy overlaps the isolated loader/save scopes")

    distinct = [plan.new_server_state, *(x for c in plan.clients
                for x in (c.native, c.clean_loader, c.previous_save, c.new_save))]
    if any(physical_overlap(x.physical, y.physical) for i, x in enumerate(distinct)
           for y in distinct[i + 1:]):
        raise ValueError("Physical client, loader, server or save scopes overlap")
    return {"mode": "pure-existing-copy-plan", "launchable": False, "applied": False,
            "oldProfilesUntouchedByValidator": True,
            "required": ("independent handle observations and new private build",
                         "explicit product-edit approval and byte-verified rollback",
                         "no-Launch preflight and independent runtime authorization")}
