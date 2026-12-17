"""Audit stock vessel/house prices from local Sailwind 1.0.3 (Steam 27456040).

Run with Python and UnityPy 1.25.4. Reads only, does not launch Unity or export assets.
"""
import argparse
import hashlib
import json
from pathlib import Path
import struct

import UnityPy


PINS = {
    "level24": "14b86e89a53e431dba255e63be6a9650f9f32f70e788678fd9f74cbfee39d0ad",
    "globalgamemanagers.assets": "6e3db89d5266eee7ee6808ad2a9995df5706abfd762cb1294cfdabff85e4e6df",
}


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def serialized_scene(data):
    for name, digest in PINS.items():
        with (data / name).open("rb") as source:
            require(hashlib.file_digest(source, "sha256").hexdigest() == digest,
                    f"{name} does not match the pinned Sailwind 1.0.3 build")
    scripts = UnityPy.load(str(data / "globalgamemanagers.assets")).file
    names = {obj.path_id: obj.read().m_Name for obj in scripts.objects.values()
             if obj.type.name == "MonoScript"}
    scene = UnityPy.load(str(data / "level24")).file
    script_files = {i + 1 for i, ext in enumerate(scene.externals)
                    if Path(ext.path).name == "globalgamemanagers.assets"}

    def component_kind(raw):
        file_id, path_id = struct.unpack_from("<iq", raw, 16)
        return names.get(path_id) if file_id in script_files else None

    def local(pointer):
        require(pointer.m_FileID == 0, "unexpected external scene object reference")
        return scene.objects[pointer.m_PathID]

    def active(go):
        transform, = [local(c.component).read() for c in go.m_Component
                      if local(c.component).type.name == "Transform"]
        while True:
            if not local(transform.m_GameObject).read().m_IsActive:
                return False
            if transform.m_Father.m_PathID == 0:
                return True
            transform = local(transform.m_Father).read()

    actual = {}
    disabled_sellers = 0
    reserved_252 = 0
    for obj in scene.objects.values():
        if obj.type.name != "MonoBehaviour":
            continue
        raw = obj.get_raw_data()
        kind = component_kind(raw)
        if kind not in ("PurchasableBoat", "SaveableObject"):
            continue
        file_id, go_id = struct.unpack_from("<iq", raw)
        require(file_id == 0, "seller object unexpectedly external")
        go = scene.objects[go_id].read()
        if kind == "SaveableObject":
            extra_count, = struct.unpack_from("<i", raw, 44)
            scene_index, = struct.unpack_from("<i", raw, 48 + 12 * extra_count)
            if scene_index == 252 and active(go):
                require("wandering storm" in go.m_Name.lower(), "#252 is no longer the native storm")
                reserved_252 += 1
            continue
        if not active(go):
            disabled_sellers += 1
            continue
        require(len(raw) == 52, "unexpected PurchasableBoat layout")
        price, = struct.unpack_from("<i", raw, 32)
        house, = struct.unpack_from("<B", raw, 48)
        peers = [local(entry.component) for entry in go.m_Component]
        saved, = [c.get_raw_data() for c in peers if c.type.name == "MonoBehaviour" and
                  component_kind(c.get_raw_data()) == "SaveableObject"]
        extra_count, = struct.unpack_from("<i", saved, 44)
        scene_index, = struct.unpack_from("<i", saved, 48 + 12 * extra_count)
        require(scene_index > 0 and scene_index not in actual and price > 0 and house in (0, 1),
                "invalid or duplicate active sale fixture")
        actual[scene_index] = (price, bool(house))
    require(len(actual) == 14 and disabled_sellers == 4 and reserved_252 == 1,
            "unexpected number of native purchase fixtures or legacy reservation")
    return actual


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sailwind_data", type=Path)
    args = parser.parse_args()
    require(UnityPy.__version__ == "1.25.4", "use UnityPy 1.25.4")
    actual = serialized_scene(args.sailwind_data)
    catalog = Path(__file__).resolve().parents[1] / "WorldServer/Data/vessels-catalog.json"
    rows = json.loads(catalog.read_text(encoding="utf-8-sig"))["vessels"]
    bundled = {row["sceneIndex"]: (row["priceGold"], row["isHouse"]) for row in rows
               if row["isHouse"] or (row["isPurchasable"] and row.get("allowNewPurchases", True))}
    require(actual == bundled, "embedded seller prices do not match the pinned game scenes")
    print("OK: 8 active native hulls and 6 houses, legacy #252 excluded from stock purchases")


if __name__ == "__main__":
    main()
