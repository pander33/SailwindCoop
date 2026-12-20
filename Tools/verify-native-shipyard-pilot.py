#!/usr/bin/env python3
"""Check only the six stock hulls of the staged native paint/repair subset.

Reads a local Steam install (UnityPy 1.25.4 and BepInEx Mono.Cecil); does not
run Unity, export assets or qualify other hulls, options or live handovers.
"""
import argparse
from pathlib import Path
import runpy
import struct
import subprocess
import sys

HERE = Path(__file__).resolve().parent
S = runpy.run_path(str(HERE / "export-vanilla-cargo-catalog.py"))
require, unpack, one = (S[n] for n in ("require", "unpack", "one"))
EXPECTED = {10: (42, 120., 27), 20: (75, 500., 27), 40: (50, 140., 31),
            50: (110, 600., 23), 80: (88, 400., 31), 90: (44, 110., 27)}
MANAGED = "9e432a88782170825e78828b273344ff96b8b51471f186de5354428916186091"


def inspect(data):
    import UnityPy
    require(UnityPy.__version__ == "1.25.4", "use UnityPy 1.25.4")
    scene = UnityPy.load(str(data / "level24")).file
    scripts = UnityPy.load(str(data / "globalgamemanagers.assets")).file
    names = {o.path_id: o.read().m_Name for o in scripts.objects.values() if o.type.name == "MonoScript"}
    script_files = {i + 1 for i, e in enumerate(scene.externals) if Path(e.path).name == "globalgamemanagers.assets"}

    def local(pointer):
        require(pointer.m_FileID == 0 and pointer.m_PathID in scene.objects, "dangling local pointer")
        return scene.objects[pointer.m_PathID]

    def active(go):
        tr, = [local(c.component).read() for c in go.m_Component if local(c.component).type.name == "Transform"]
        seen = set()
        while True:
            if not local(tr.m_GameObject).read().m_IsActive:
                return False
            parent = tr.m_Father
            if parent.m_PathID == 0:
                return True
            require(parent.m_PathID not in seen and len(seen) < 32, "cyclic hull transform")
            seen.add(parent.m_PathID)
            tr = local(parent).read()

    def kind(raw):
        fd, pid = unpack("iq", raw, 16)
        return names.get(pid) if fd in script_files else None

    actual = {}
    for o in scene.objects.values():
        if o.type.name != "MonoBehaviour":
            continue
        seller = o.get_raw_data()
        if kind(seller) != "PurchasableBoat":
            continue
        fd, gid = unpack("iq", seller, 0)
        require(fd == 0, "external seller object")
        go = scene.objects[gid].read()
        if not active(go):
            continue
        peers = {}
        for ref in go.m_Component:
            comp = local(ref.component)
            if comp.type.name != "MonoBehaviour":
                continue
            raw = comp.get_raw_data()
            key = kind(raw)
            if key in {"SaveableObject", "BoatDamage", "BoatCustomColors"}:
                require(key not in peers, "ambiguous hull component")
                peers[key] = raw
        saved = peers.get("SaveableObject")
        require(saved is not None, "native seller lacks a save identity")
        extras = one("i", saved, 44)
        require(0 <= extras < 128, "invalid saved hull layout")
        hull = one("i", saved, 48 + 12 * extras)
        if hull not in EXPECTED:
            continue
        damage, colors = peers.get("BoatDamage"), peers.get("BoatCustomColors")
        require(hull not in actual and len(seller) == 52 and seller[48] == 0 and damage and
                len(damage) == 104 and colors and all(b[12] == 1 for b in (seller, saved, damage, colors)),
                "duplicate, inactive or changed hull component")
        # BoatDamage.waterUnitsCapacity is the ninth serialized float.
        value, capacity = one("i", seller, 32), one("f", damage, 64)
        # Native ApplyColor's first five slot indices: trim, main, upper, roof, masts.
        pos, mask = 32, 0
        for slot in range(6):  # mainHullsExtra belongs to the existing main paint slot
            count = one("i", colors, pos); pos += 4
            require(0 <= count <= 256, "invalid paint renderer list")
            if count and slot < 5:
                mask |= 1 << slot
            for _ in range(count):
                fd, pid = unpack("iq", colors, pos); pos += 12
                require(fd == 0 and pid in scene.objects and scene.objects[pid].type.name == "MeshRenderer",
                        "unresolved paint renderer")
        require(len(colors) - pos >= 6 * 12, "invalid paint material list")
        actual[hull] = (value, capacity, mask)
    require(actual == EXPECTED, f"changed paint/repair domain data: {actual}")
    return actual


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data", type=Path, required=True)
    parser.add_argument("--cecil", type=Path)
    args = parser.parse_args()
    facts = inspect(args.data)
    cecil = args.cecil or args.data.parent / "BepInEx" / "core" / "Mono.Cecil.dll"
    proc = subprocess.run(["pwsh", "-NoProfile", "-File", str(HERE / "Test-NativeCommerceContracts.ps1"),
                           "-GameAssembly", str(args.data / "Managed" / "Assembly-CSharp.dll"),
                           "-CecilPath", str(cecil), "-Only", "Shipyard"], capture_output=True, text=True)
    require(proc.returncode == 0 and ("shipyard-paint-repair: " + MANAGED) in proc.stdout.splitlines(),
            "native shipyard paint/repair code changed or was unreadable: " + proc.stderr[:240])
    for hull, (price, capacity, mask) in sorted(facts.items()):
        print(f"hull {hull}: base {price}, capacity {capacity:g}, paint mask {mask}")
    print(f"Verified six native paint/repair data bindings and managed contract {MANAGED}; no live activation.")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, ImportError, struct.error) as error:
        print("Shipyard audit failed: " + str(error), file=sys.stderr)
        sys.exit(1)
