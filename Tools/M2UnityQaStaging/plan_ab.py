"""Validate a prospective, isolated M2 A/B Unity QA layout. Read only."""
import argparse
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
import stat

from windows_paths import below, get_existing, local_low_path, observe_open_file, physical_overlap, projected_path

CHUNK = 1024 * 1024
HEX64 = re.compile(r"[0-9A-Fa-f]{64}")
RUN = re.compile(r"[0-9a-f]{32}")
COMMIT = re.compile(r"[0-9a-f]{40}")
NAME = re.compile(r"[A-Za-z0-9_. +-]+")
DEVICES = {"CON", "PRN", "AUX", "NUL"} | {
    f"{family}{i}" for family in ("COM", "LPT") for i in range(10)
}
GAME_ROOT = {
    "Sailwind.exe", "UnityPlayer.dll", "UnityCrashHandler64.exe", "winhttp.dll",
}
GAME_TREES = ("Sailwind_Data", "MonoBleedingEdge", "BepInEx/core")
GAME_REQUIRED = GAME_ROOT | {
    "Sailwind_Data/app.info", "Sailwind_Data/globalgamemanagers",
    "Sailwind_Data/Managed/Assembly-CSharp.dll",
    "MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll",
    "BepInEx/core/BepInEx.Preloader.dll",
}
REQUIRED = {
    "game": GAME_REQUIRED,
    "client": {"SailwindCoop.dll", "LiteNetLib.dll"},
    "devconsole": {"SailwindCoopDevConsole.dll"},
    "server": {"SailwindCoop.Server.exe", "SailwindCoop.Server.dll", "LiteNetLib.dll",
               "SailwindCoop.Server.Contracts.dll", "SailwindCoop.Server.deps.json",
               "SailwindCoop.Server.runtimeconfig.json"},
    "harness": {"Run-M2FinalUnityQa.ps1", "M2-FinalServerSupervisor.ps1"},
}
HARNESS_PINS = {
    "Run-M2FinalUnityQa.ps1": "c2a13b3fefef676f96c9d61288e03714f359d8938700ee196565ab0b4d9a7ca4",
    "M2-FinalServerSupervisor.ps1": "35696abd154b9149bb8de4417494d39e9b50ddc83499cda46bf91ab04b1306aa",
}
STOCK_MANAGED_SHA = "3721a35947d2ea75803a34d3e8f02a723e85bbd7ee191a3f7c19af2fccffeb71"


def relative(value):
    if not isinstance(value, str) or not value:
        raise ValueError("Empty or invalid relative path")
    chunks = value.split("/")
    for part in chunks:
        if (not NAME.fullmatch(part) or part in (".", "..") or part[-1] in ". " or
                part.split(".", 1)[0].upper() in DEVICES):
            raise ValueError(f"Unsafe relative component: {value!r}")
    return tuple(chunks)


def win_path(value):
    p = Path(value)
    if (not p.is_absolute() or not re.fullmatch(r"[A-Za-z]:", p.drive) or
            ".." in p.parts or p == p.parent):
        raise ValueError(f"Expected a local absolute non-root path: {value!r}")
    # Disallow Win32 normalization to another destination or NTFS data streams.
    for part in p.parts[1:]:
        if (part[-1] in ". " or any(ord(char) < 32 or char in '<>:"|?*' for char in part) or
                part.split(".", 1)[0].upper() in DEVICES):
            raise ValueError(f"Unsafe absolute path component: {value!r}")
    # Restrict to fixed local drives before touching any filesystem entry.
    drive_type = ctypes.windll.kernel32.GetDriveTypeW
    drive_type.argtypes = (ctypes.c_wchar_p,)
    drive_type.restype = ctypes.c_uint
    if drive_type(str(p.anchor)) != 3:
        raise ValueError(f"Not a local fixed drive: {value!r}")
    return p


def check_nodes(path, directory, allow_absent=False):
    for node in (*reversed(path.parents), path):
        try:
            entry = node.lstat()
        except FileNotFoundError:
            if allow_absent:
                continue
            raise
        if entry.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError(f"Reparse point refused: {node}")
        if node == path and allow_absent:
            raise ValueError(f"Path already exists: {node}")
        expects_directory = node != path or directory
        if not (stat.S_ISDIR(entry.st_mode) if expects_directory else stat.S_ISREG(entry.st_mode)):
            raise ValueError(f"Unexpected path kind: {node}")


def read_checked(path, expected, limit=None, *, pinned_identity=None, pinned_root=None, pinned_tail=()):
    if not HEX64.fullmatch(expected):
        raise ValueError(f"Malformed SHA pin: {path}")
    check_nodes(path, False)
    first = path.lstat()
    checksum = hashlib.sha256()
    data = None
    with path.open("rb") as stream:
        # This observes the data handle itself, not just another open by pathname.
        # It also rejects every leaf whose link count is not exactly one.
        physical = observe_open_file(stream, path)
        if pinned_identity is not None:
            if not equal_identity(physical, pinned_identity):
                raise ValueError("Opened inventory is not the prechecked physical file")
        elif (pinned_root is None or not pinned_tail or not below(physical, pinned_root) or
                physical.parts != pinned_root.parts + tuple(part.casefold() for part in pinned_tail)):
            raise ValueError("Opened artifact is not under the exact prechecked input root")
        opened = os.fstat(stream.fileno())
        if identity(opened) != identity(first):
            raise ValueError(f"File changed before read: {path}")
        if limit is None:
            for chunk in iter(lambda: stream.read(CHUNK), b""):
                checksum.update(chunk)
        else:
            data = stream.read(limit + 1)
            if len(data) > limit:
                raise ValueError(f"Input too large: {path}")
            checksum.update(data)
        if (not equal_identity(observe_open_file(stream, path), physical) or
                identity(os.fstat(stream.fileno())) != identity(first)):
            raise ValueError(f"File changed during read: {path}")
    check_nodes(path, False)
    if identity(path.lstat()) != identity(first) or checksum.hexdigest() != expected.lower():
        raise ValueError(f"File changed or SHA pin mismatch: {path}")
    return data


def identity(i):
    return i.st_dev, i.st_ino, i.st_mode, i.st_size, i.st_mtime_ns


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate manifest key: {key}")
        result[key] = value
    return result


def approved_inventory(plan):
    if (set(plan) != {"sourceCommit", "run", "ports", "files"} or
            not COMMIT.fullmatch(plan["sourceCommit"]) or
            not RUN.fullmatch(plan["run"]) or int(plan["run"], 16) == 0):
        raise ValueError("Invalid source commit or fresh run ID")
    ports = plan["ports"]
    if (set(ports) != {"server", "A", "B"} or
            any(type(n) is not int or not 49152 <= n <= 65535 for n in ports.values()) or
            len(set(ports.values())) != 3):
        raise ValueError("Three distinct private fixture ports in the dynamic range are required")
    files = plan["files"]
    if set(files) != set(REQUIRED):
        raise ValueError("Unknown or missing artifact group")
    for group, required in REQUIRED.items():
        pins = files[group]
        if not isinstance(pins, dict) or not required.issubset(pins):
            raise ValueError(f"Missing required pin in {group}")
        seen = set()
        for p, sha in pins.items():
            chunks = relative(p)
            key = p.casefold()
            if key in seen or not isinstance(sha, str) or not HEX64.fullmatch(sha):
                raise ValueError(f"Duplicate name or invalid pin: {p}")
            seen.add(key)
            if group == "game":
                if p not in GAME_ROOT and not any(p.startswith(d + "/") for d in GAME_TREES):
                    raise ValueError(f"Unexpected native content: {p}")
            elif group in ("devconsole", "harness") and p not in required:
                raise ValueError(f"Unexpected {group} file: {p}")
            elif group == "server" and p not in required:
                raise ValueError(f"Unexpected server payload: {p}")
            elif group == "client" and p not in required:
                optional = {"Facepunch.Steamworks.Win64.dll", "steam_api64.dll", "sounds/landho.wav",
                            "native/sailwind_opus.dll", "native/sailwind_rnnoise.dll"}
                if p not in optional:
                    raise ValueError(f"Unexpected client dependency: {p}")
            if "/".join(chunks) != p:
                raise ValueError(f"Noncanonical pin: {p}")
    for p, sha in HARNESS_PINS.items():
        if files["harness"][p].lower() != sha:
            raise ValueError(f"M2 scripts do not match the reviewed bytes: {p}")
    if files["game"]["Sailwind_Data/Managed/Assembly-CSharp.dll"].lower() != STOCK_MANAGED_SHA:
        raise ValueError("Managed game DLL does not match the accepted Sailwind 1.0.5 build")
    return files


def game_inventory(source):
    exact = set(GAME_ROOT)
    for tree in GAME_TREES:
        folder = source.joinpath(*relative(tree))
        check_nodes(folder, True)
        for directory, children, names in os.walk(folder, followlinks=False, onerror=raise_error):
            here = Path(directory)
            for child in children:
                check_nodes(here / child, True)
            for child in names:
                path = here / child
                check_nodes(path, False)
                rel = path.relative_to(source).as_posix()
                relative(rel)
                exact.add(rel)
    return exact


def raise_error(error):
    raise error


def lexical_overlaps(p, q):
    return p == q or p.is_relative_to(q) or q.is_relative_to(p)


def require_lexically_disjoint(paths, label):
    paths = list(paths)
    if any(lexical_overlaps(p, q) for i, p in enumerate(paths) for q in paths[i + 1:]):
        raise ValueError(f"Lexically overlapping {label}")


def equal_identity(left, right):
    return left.volume == right.volume and left.parts == right.parts and left.anchor_id == right.anchor_id


def observe_existing_or_projected_directory(path):
    try:
        path.lstat()
    except FileNotFoundError:
        return projected_path(path, check_nodes)
    return get_existing(path, True, check_nodes)


def precheck_input_perimeter(*, temp, tmp, observed_temp, known_local_low, profile_local_low,
                             sources, inventory):
    temp_id = get_existing(temp, True, check_nodes)
    if any(not equal_identity(temp_id, get_existing(p, True, check_nodes))
           for p in (tmp, observed_temp)):
        raise ValueError("TEMP/TMP disagree with the launcher .NET temp directory")
    local_low_id = get_existing(known_local_low, True, check_nodes)
    if not equal_identity(local_low_id, get_existing(profile_local_low, True, check_nodes)):
        raise ValueError("Windows LocalLow Known Folder differs from the launcher profile save base")
    if physical_overlap(temp_id, local_low_id):
        raise ValueError("Disposable temp intersects the LocalLow save base")

    base = temp / "SailwindCoop.UnityQA"
    base_id = observe_existing_or_projected_directory(base)
    if not below(base_id, temp_id) or base_id.parts != temp_id.parts + ("sailwindcoop.unityqa",):
        raise ValueError("Disposable fixture parent resolves outside the exact .NET temp namespace")

    source_ids = {key: get_existing(path, True, check_nodes) for key, path in sources.items()}
    input_ids = list(source_ids.values())
    if any(physical_overlap(a, b) for i, a in enumerate(input_ids) for b in input_ids[i + 1:]):
        raise ValueError("Resolved input roots overlap")
    manifest_id = get_existing(inventory, False, check_nodes)
    if any(physical_overlap(input_id, protected)
           for input_id in [*input_ids, manifest_id] for protected in (base_id, local_low_id)):
        raise ValueError("Resolved input intersects disposable fixture namespace or LocalLow/save space")
    return temp_id, local_low_id, base_id, source_ids, manifest_id


def validate_physical_paths(*, target, clients, saves, perimeter_options, initial_perimeter):
    perimeter = precheck_input_perimeter(**perimeter_options)
    if perimeter != initial_perimeter:
        raise ValueError("Canonical input perimeter changed since before the inventory read")
    temp_id, local_low_id, base_id, source_ids, manifest_id = perimeter

    target_id = projected_path(target, check_nodes)
    if (not below(target_id, base_id) or
            target_id.parts != temp_id.parts + ("sailwindcoop.unityqa", target.name)):
        raise ValueError("Resolved fixture root is outside the exact disposable temp namespace")
    client_ids = {tag: projected_path(path, check_nodes) for tag, path in clients.items()}
    for tag, path_id in client_ids.items():
        if not below(path_id, target_id) or path_id.parts != target_id.parts + ("client" + tag.lower(),):
            raise ValueError(f"Resolved client {tag} is outside the intended fixture root")
    save_ids = {tag: projected_path(path, check_nodes) for tag, path in saves.items()}
    for tag, path_id in save_ids.items():
        if (not below(path_id, local_low_id) or path_id.parts !=
                local_low_id.parts + ("raw lion workshop", saves[tag].name.casefold())):
            raise ValueError(f"Resolved save {tag} is outside its disposable product namespace")
    if (physical_overlap(client_ids["A"], client_ids["B"]) or
            physical_overlap(save_ids["A"], save_ids["B"]) or
            any(physical_overlap(target_id, save_id) for save_id in save_ids.values())):
        raise ValueError("Physical fixture or save roots overlap")

    return temp_id, local_low_id, target_id, client_ids, save_ids, source_ids, manifest_id


def current_windows_profile():
    profile_api = ctypes.windll.shell32.SHGetFolderPathW
    profile_api.argtypes = (ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_uint, ctypes.c_wchar_p)
    profile_api.restype = ctypes.c_long
    profile_buffer = ctypes.create_unicode_buffer(260)
    if profile_api(None, 0x28, None, 0, profile_buffer) != 0:
        raise ValueError("Windows did not provide the current profile directory")
    return profile_buffer.value


def main():
    if os.name != "nt":
        raise ValueError("This plan describes a Windows Unity install")
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("inventory", "inventory-sha", "game", "client", "devconsole", "server", "harness"):
        parser.add_argument("--" + key, required=True)
    parser.add_argument("--launcher-temp", required=True, help="effective .NET temp observed in the actual launcher context")
    opt = parser.parse_args()
    inventory = win_path(opt.inventory)
    temp = win_path(os.environ["TEMP"])
    tmp = win_path(os.environ["TMP"])
    if tmp != temp:
        raise ValueError("TEMP and TMP must designate the same fixed local directory")
    reported_profile = win_path(os.environ["USERPROFILE"])
    profile = win_path(current_windows_profile())
    if profile != reported_profile:
        raise ValueError("USERPROFILE is not the Windows current user profile")
    check_nodes(temp, True)
    check_nodes(profile, True)
    observed_temp = win_path(opt.launcher_temp)
    profile_local_low = profile / "AppData" / "LocalLow"
    known_local_low = win_path(local_low_path())
    sources = {key: win_path(getattr(opt, key)) for key in REQUIRED}
    require_lexically_disjoint(sources.values(), "source roots")
    for path in [*sources.values(), inventory]:
        if any(lexical_overlaps(path, blocked) for blocked in (known_local_low, profile_local_low,
                                                              temp / "SailwindCoop.UnityQA")):
            raise ValueError(f"Input overlaps a protected namespace: {path}")
    perimeter_options = dict(temp=temp, tmp=tmp, observed_temp=observed_temp,
                             known_local_low=known_local_low, profile_local_low=profile_local_low,
                             sources=sources, inventory=inventory)
    initial_perimeter = precheck_input_perimeter(**perimeter_options)
    plan = json.loads(read_checked(inventory, opt.inventory_sha, limit=2 * CHUNK,
                                  pinned_identity=initial_perimeter[-1]),
                      object_pairs_hook=unique_object)
    files = approved_inventory(plan)
    run = plan["run"]
    target = temp / "SailwindCoop.UnityQA" / run
    products = {tag: f"SailwindCoopUnityQA_{run}_{tag}" for tag in ("A", "B")}
    clients = {tag: target / ("client" + tag) for tag in products}
    saves = {tag: profile / "AppData/LocalLow/Raw Lion Workshop" / value
             for tag, value in products.items()}
    protected = [target, *saves.values()]
    for path in protected:
        check_nodes(path, True, allow_absent=True)
    require_lexically_disjoint(protected, "prospective fixture and save roots")

    physical_options = dict(target=target, clients=clients, saves=saves,
                            perimeter_options=perimeter_options, initial_perimeter=initial_perimeter)
    before = validate_physical_paths(**physical_options)
    if set(files["game"]) != game_inventory(sources["game"]):
        raise ValueError("Approved game file pins do not match the exact read-only inventory")
    for group, pins in files.items():
        for rel, sha in sorted(pins.items()):
            parts = relative(rel)
            read_checked(sources[group].joinpath(*parts), sha, pinned_root=initial_perimeter[-2][group],
                         pinned_tail=parts)
    # Recheck observations after hashing; no handles or leases carry to any writer.
    if validate_physical_paths(**physical_options) != before:
        raise ValueError("Physical path observations changed during the inventory read")

    result = {
        "mode": "read-only-plan",
        "launchable": False,
        "pathIsolation": "canonical-handle-observations-only; no lease",
        "binaryProvenance": "not-derived; reviewed digest pins matched",
        "launcherTempEvidence": "supplied by caller; matched Windows TEMP/TMP by handle",
        "sourceCommit": plan["sourceCommit"],
        "run": run,
        "root": str(target),
        "profile": str(profile),
        "plannedBindAddress": "127.0.0.1",
        "serverPort": plan["ports"]["server"],
        "devA": plan["ports"]["A"], "devB": plan["ports"]["B"],
        "productA": products["A"], "productB": products["B"],
        "clientRoots": {key: str(value) for key, value in clients.items()},
        "saveRootsCheckedAbsentAtListedPaths": {key: str(value) for key, value in saves.items()},
        "verifiedFileCounts": {key: len(pins) for key, pins in files.items()},
        "pending": [
            "Independently reopen and hold canonical handles, recompute launcher TEMP and LocalLow, and revalidate the exact roots before any write.",
            "Review a separate writer binding these pinned inputs to new A/B copies.",
            "Validate the authorized product transformation and round-trip both PlayerSettings assets.",
            "Generate isolated config and pinned per-run M2 supervisor manifest in the verified layout.",
            "Run the existing dry preflight, including current game process and occupied port checks.",
        ],
    }
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
