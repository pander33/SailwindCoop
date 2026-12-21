"""Prepare the reviewed one-client Windows QA observer. Never starts a process."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import tempfile

import UnityPy


def regular(path: Path, directory: bool) -> None:
    for node in (path, *path.parents):
        info = node.lstat()
        if info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError(f"Alias refused: {node}")
        classify = stat.S_ISDIR if node != path or directory else stat.S_ISREG
        if not classify(info.st_mode):
            raise ValueError(f"Unexpected file type: {node}")


def digest(path: Path) -> str:
    with path.open("rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest().upper()


def stage() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("run", "reference", "scratch", "coop", "coop-sha", "witness", "witness-sha", "litenetlib", "litenetlib-sha"):
        parser.add_argument("--" + key, required=True)
    opt = parser.parse_args()
    if not re.fullmatch(r"[a-f0-9]{32}", opt.run) or int(opt.run, 16) == 0:
        raise ValueError("Invalid run")
    scratch = Path(os.path.abspath(opt.scratch))
    if scratch == scratch.parent or any(
        Path(os.path.abspath(value)) != scratch
        for value in (os.environ["TEMP"], os.environ["TMP"], tempfile.gettempdir())
    ):
        raise ValueError("Explicit non-root TEMP/TMP and effective scratch must identify the same directory")
    regular(scratch, True)
    source = Path(os.path.abspath(opt.reference))
    regular(source, True)
    run_root = scratch / "SailwindCoop.UnityQA" / opt.run
    if run_root.parent.exists():
        regular(run_root.parent, True)
    if run_root.exists() or run_root.is_symlink() or source == run_root or source.is_relative_to(run_root):
        raise ValueError("Run must be fresh and not overlap the reference")
    for path, expected in (
        (Path(opt.coop), opt.coop_sha),
        (Path(opt.witness), opt.witness_sha),
        (Path(opt.litenetlib), opt.litenetlib_sha),
    ):
        regular(path.absolute(), False)
        if not re.fullmatch(r"[0-9A-Fa-f]{64}", expected) or digest(path) != expected.upper():
            raise ValueError("Private plugin input does not match the reviewed pin")

    game = run_root / "clientA"
    game.mkdir(parents=True, exist_ok=False)
    for name in ("Sailwind.exe", "UnityPlayer.dll", "UnityCrashHandler64.exe", "winhttp.dll"):
        regular(source / name, False)
        shutil.copyfile(source / name, game / name)
    (game / "doorstop_config.ini").write_text(
        "[General]\nenabled = true\ntarget_assembly=BepInEx\\core\\BepInEx.Preloader.dll\n"
        "redirect_output_log = false\nboot_config_override =\nignore_disable_switch = false\n"
        "[UnityMono]\ndll_search_path_override =\ndebug_enabled = false\n",
        encoding="ascii", newline="\n",
    )
    for name in ("Sailwind_Data", "MonoBleedingEdge", "BepInEx/core"):
        directory = source / name
        regular(directory, True)
        for folder, dirs, files in os.walk(directory, followlinks=False):
            here = Path(folder)
            for sub in dirs:
                regular(here / sub, True)
            for file in files:
                regular(here / file, False)
        shutil.copytree(directory, game / name)
    for folder, filename, src in (
        ("SailwindCoop", "SailwindCoop.dll", opt.coop),
        ("EmbeddedOwnerManifestQa", "SailwindCoop.EmbeddedOwnerManifestQa.dll", opt.witness),
    ):
        target = game / "BepInEx/plugins" / folder / filename
        target.parent.mkdir(parents=True, exist_ok=False)
        shutil.copyfile(src, target)

    shutil.copyfile(opt.litenetlib, game / "BepInEx/plugins/SailwindCoop/LiteNetLib.dll")
    product = f"SailwindCoopUnityQA_{opt.run}_A"
    asset = game / "Sailwind_Data/globalgamemanagers"
    env = UnityPy.load(str(asset))
    obj, = [item for item in env.objects if item.type.name == "PlayerSettings"]
    data = obj.read_typetree()
    if data["companyName"] != "Raw Lion Workshop":
        raise ValueError("Unexpected game company")
    data["productName"] = product
    obj.save_typetree(data)
    asset.write_bytes(obj.assets_file.save())
    (game / "Sailwind_Data/app.info").write_text(f"Raw Lion Workshop\n{product}\n", encoding="utf-8")
    reread = UnityPy.load(str(asset))
    check, = [item.read_typetree() for item in reread.objects if item.type.name == "PlayerSettings"]
    if check["productName"] != product or check["companyName"] != "Raw Lion Workshop":
        raise ValueError("Fresh A product did not survive asset round-trip")
    payload = []
    for path in sorted(game.rglob("*")):
        if path.is_file():
            regular(path, False)
            payload.append({"path": path.relative_to(game).as_posix(), "sha256": digest(path)})
    payload_path = run_root / "approved-inputs.json"
    payload_path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    pins = {
        "payloadManifestSha256": digest(payload_path),
        "run": opt.run,
        "product": product,
        "childTempRoot": str(scratch),
        "productAssetSha256": digest(asset),
        "exeSha256": digest(game / "Sailwind.exe"),
        "coopSha256": digest(game / "BepInEx/plugins/SailwindCoop/SailwindCoop.dll"),
        "witnessSha256": digest(game / "BepInEx/plugins/EmbeddedOwnerManifestQa/SailwindCoop.EmbeddedOwnerManifestQa.dll"),
        "liteNetLibSha256": digest(game / "BepInEx/plugins/SailwindCoop/LiteNetLib.dll"),
    }
    (run_root / "staged.json").write_text(json.dumps(pins, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(pins, indent=2))


if __name__ == "__main__":
    stage()
