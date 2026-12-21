"""Read-only, non-launching existing-copy observations; never a launcher receipt."""
import sys

sys.dont_write_bytecode = True

import argparse
from importlib.metadata import version
import json
import os
from pathlib import PureWindowsPath
import re
from uuid import UUID

from existing_copy_contract import (
    APP_INFO, BASE_FILES, COMPANY, MANAGERS, OWNED_EDIT_FILES, SHA, exact_inventory,
    expected_product,
)
from plan_ab import (
    STOCK_MANAGED_SHA, check_nodes, current_windows_profile, local_low_path,
    observe_existing_or_projected_directory,
    read_checked, unique_object, win_path,
)
from windows_paths import below, get_existing, physical_overlap, projected_path

PARSER_VERSION = "1.25.4"
NAMESPACE = "SailwindCoop.ExistingCopyQA"
MAX_BYTES = 64 * 1024 * 1024
RECEIPT_MAX = 65536
MANAGED = "Sailwind_Data/Managed/Assembly-CSharp.dll"
PRODUCT = re.compile(r"[A-Za-z0-9][A-Za-z0-9_-]{0,63}")


def exact_keys(obj, keys):
    if type(obj) is not dict or set(obj) != set(keys):
        raise ValueError("Unexpected local receipt schema")


def decode_pins(data):
    doc = json.loads(data, object_pairs_hook=unique_object)
    exact_keys(doc, ("format", "A", "B"))
    if doc["format"] != 1 or type(doc["format"]) is not int:
        raise ValueError("Unexpected local receipt version")
    copies = {}
    for tag in "AB":
        row = doc[tag]
        exact_keys(row, ("root", "volume", "serial", "id", "product", "files"))
        path = PureWindowsPath(row["root"])
        if (not path.is_absolute() or not re.fullmatch(r"[A-Za-z]:", path.drive)
                or ".." in path.parts or path == path.parent):
            raise ValueError("Invalid copy root pin")
        if (type(row["serial"]) is not int or not 0 < row["serial"] < 2**64 or
                not re.fullmatch(r"[0-9a-f]{32}", row["id"]) or not int(row["id"], 16)):
            raise ValueError("Invalid Windows directory identity pin")
        if not PRODUCT.fullmatch(row["product"]) or row["product"].casefold() == "sailwind":
            raise ValueError("Invalid existing disposable product")
        exact_keys(row["files"], BASE_FILES + OWNED_EDIT_FILES)
        files = exact_inventory(tuple(row["files"].items()), BASE_FILES + OWNED_EDIT_FILES, "native pins")
        copies[tag] = (path, UUID(row["volume"]), (row["serial"], bytes.fromhex(row["id"])),
                       row["product"], files)
    if copies["A"][3].casefold() == copies["B"][3].casefold():
        raise ValueError("The previous product namespaces must be distinct")
    if any(p[4][MANAGED] != STOCK_MANAGED_SHA for p in copies.values()):
        raise ValueError("Both copy receipts must pin the reviewed 1.0.5 managed assembly")
    if any(copies["A"][4][name] != copies["B"][4][name] for name in BASE_FILES):
        raise ValueError("Both copies must share the same baseline executable bytes")
    return copies


def parse_app_info(data):
    body = data.decode("utf-8-sig")
    match = re.fullmatch(re.escape(COMPANY) + r"(?P<newline>\r?\n)(?P<product>" +
                         PRODUCT.pattern + r")(?:(?P=newline))?", body)
    if not match:
        raise ValueError("Unrecognized app.info")
    return match["product"]


def playersettings_product(data):
    if version("UnityPy") != PARSER_VERSION:
        raise ValueError("The pinned Unity asset parser version is unavailable")
    from UnityPy.enums import FileType
    from UnityPy.files import SerializedFile
    from UnityPy.helpers.ImportHelper import check_file_type

    kind, reader = check_file_type(data)
    if kind != FileType.AssetsFile:
        raise ValueError("Only a serialized globalgamemanagers asset is expected")
    assets = SerializedFile(reader, name="globalgamemanagers")
    candidates = [o for o in assets.objects.values() if o.type.name == "PlayerSettings"]
    if len(candidates) != 1:
        raise ValueError("Expected exactly one native PlayerSettings record")
    # Read a built-in type tree without traversing PPtrs, asset dependencies, or files.
    tree = candidates[0].read_typetree(wrap=False)
    product = tree.get("productName")
    if tree.get("companyName") != COMPANY or not isinstance(product, str) or not PRODUCT.fullmatch(product):
        raise ValueError("Unexpected native PlayerSettings product/company")
    return product


def root_pin_matches(path, actual, pin):
    expected_path, volume, anchor_id, _product, _files = pin
    return (PureWindowsPath(path) == expected_path and not actual.absent and actual.volume == volume
            and actual.anchor_id == anchor_id
            and actual.parts == tuple(part.casefold() for part in expected_path.parts[1:]))


def observe_inputs(roots, physical, pins, read=read_checked, parse=playersettings_product):
    # Both roots must pass before any game bytes are read.
    if any(not root_pin_matches(roots[t], physical[t], pins[t]) for t in "AB"):
        raise ValueError("An audited copy does not match the independent local pin")
    products = {}
    managers = {}
    for tag in "AB":
        _root, _volume, _directory, product, pins_by_file = pins[tag]
        for name in BASE_FILES + OWNED_EDIT_FILES:
            tail = tuple(name.split("/"))
            limit = 4096 if name == APP_INFO else 16 * 1024 * 1024 if name == MANAGERS else MAX_BYTES
            data = read(roots[tag].joinpath(*tail), pins_by_file[name], limit=limit,
                        pinned_root=physical[tag], pinned_tail=tail)
            if name == APP_INFO and parse_app_info(data) != product:
                raise ValueError("app.info product does not match independent local pin")
            if name == MANAGERS:
                managers[tag] = data
        products[tag] = product
    # Both complete pin sets and both app.info records precede any Unity parser work.
    for tag in "AB":
        if parse(managers[tag]) != products[tag]:
            raise ValueError("PlayerSettings product does not match independent local pin")
    return products


def require_fresh_child(child, parent, tail):
    if (not below(child, parent) or child.parts != parent.parts + (tail,) or
            child.absent != parent.absent + (tail,) or child.anchor_id != parent.anchor_id):
        raise ValueError("Fresh child is not pinned to the exact observed ancestor")


def collect(opt):
    roots = {tag: win_path(getattr(opt, "copy_" + tag.lower())) for tag in "AB"}
    receipt = win_path(opt.pins)
    temp, tmp, declared = map(win_path, (os.environ["TEMP"], os.environ["TMP"], opt.launcher_temp))
    if temp != tmp or temp != declared:
        raise ValueError("Declared .NET launcher TEMP and Windows TEMP/TMP differ")
    profile = win_path(current_windows_profile())
    if profile != win_path(os.environ["USERPROFILE"]):
        raise ValueError("Windows profile disagreement")
    low = win_path(local_low_path())
    if low != profile / "AppData" / "LocalLow":
        raise ValueError("LocalLow redirection is not supported")
    approve_dir = temp / "SailwindCoop.ExistingCopyQA.Receipts"
    namespace = temp / NAMESPACE
    if receipt.parent != approve_dir or not re.fullmatch(r"[a-z0-9_-]{1,48}\.json", receipt.name):
        raise ValueError("Pins must be a named direct file in the private TEMP receipt directory")
    read_dir = lambda path: get_existing(path, True, check_nodes)
    temp_observed, profile_observed, low_observed, receipt_parent = map(
        read_dir, (temp, profile, low, approve_dir))
    if (not below(low_observed, profile_observed) or
            low_observed.parts != profile_observed.parts + ("appdata", "locallow") or
            physical_overlap(temp_observed, low_observed) or
            not below(receipt_parent, temp_observed) or
            receipt_parent.parts != temp_observed.parts + (approve_dir.name.casefold(),)):
        raise ValueError("Canonical TEMP, receipt directory or LocalLow disagreement")
    native = {tag: read_dir(roots[tag]) for tag in "AB"}
    if (physical_overlap(native["A"], native["B"]) or
            any(physical_overlap(item, other) for item in native.values()
                for other in (temp_observed, profile_observed, low_observed))):
        raise ValueError("Copy roots overlap each other or a protected namespace")
    ns = observe_existing_or_projected_directory(namespace)
    if not below(ns, temp_observed) or ns.parts != temp_observed.parts + (NAMESPACE.casefold(),):
        raise ValueError("Unexpected QA namespace")
    if ns.absent:
        require_fresh_child(ns, temp_observed, NAMESPACE.casefold())
    run_root = projected_path(namespace / opt.run, check_nodes)
    require_fresh_child(run_root, ns, opt.run)
    pins = decode_pins(read_checked(receipt, opt.pins_sha, limit=RECEIPT_MAX,
                                    pinned_root=receipt_parent, pinned_tail=(receipt.name,)))
    prospective = {tag: expected_product(opt.run, tag) for tag in "AB"}
    if {p.casefold() for p in prospective.values()} & {pin[3].casefold() for pin in pins.values()}:
        raise ValueError("Previous product aliases a prospective one")
    company = low / COMPANY
    company_id = read_dir(company)
    if not below(company_id, low_observed) or company_id.parts != low_observed.parts + (COMPANY.casefold(),):
        raise ValueError("Unexpected canonical company directory")
    for prod in prospective.values():
        require_fresh_child(projected_path(company / prod, check_nodes), company_id, prod.casefold())
    for pin in pins.values():
        old = read_dir(company / pin[3])
        if not below(old, company_id) or old.parts != company_id.parts + (pin[3].casefold(),):
            raise ValueError("Unexpected previous test profile location")
    observe_inputs(roots, native, pins)
    if any(read_dir(roots[tag]) != native[tag] for tag in "AB"):
        raise ValueError("An audited copy directory changed during collection")
    if (read_dir(temp) != temp_observed or read_dir(low) != low_observed or
            read_dir(company) != company_id or observe_existing_or_projected_directory(namespace) != ns):
        raise ValueError("A protected or disposable ancestor changed during collection")
    require_fresh_child(projected_path(namespace / opt.run, check_nodes), ns, opt.run)
    for prod in prospective.values():
        require_fresh_child(projected_path(company / prod, check_nodes), company_id, prod.casefold())
    return {
        "mode": "redacted-read-only-existing-copy",
        "launchable": False,
        "applied": False,
        "copyNativePinsAndProductMatch": {"A": True, "B": True},
        "localLowAndFreshRunAndNativeSavePathsObserved": True,
        "declaredLauncherTempMatchesWindowsTemp": True,
        "actualLauncherTempIndependentlyMeasuredByCollector": False,
        "playerPrefsLoaderAndRollbackNotVerified": True,
    }


class RedactedParser(argparse.ArgumentParser):
    def error(self, _message):
        self.exit(2, "Invalid arguments; see --help. No launch authorized.\n")


def main(argv=None):
    parser = RedactedParser(prog="collect_existing_copy.py", description=__doc__, allow_abbrev=False)
    for key in ("copy-a", "copy-b", "pins", "pins-sha", "launcher-temp", "run"):
        parser.add_argument("--" + key, required=True)
    opt = parser.parse_args(argv)
    if (os.name != "nt" or not re.fullmatch(r"[0-9a-f]{32}", opt.run)
            or not int(opt.run, 16) or not SHA.fullmatch(opt.pins_sha)):
        parser.exit(2, "Read-only preflight requires Windows and exact run/receipt pins.\n")
    try:
        result = collect(opt)
    except Exception as exc:
        # Never echo Windows paths, file IDs, products or parser payloads.
        parser.exit(1, f"Read-only preflight refused ({type(exc).__name__}); no launch authorized.\n")
    print(json.dumps(result, sort_keys=True))


if __name__ == "__main__":
    main()
