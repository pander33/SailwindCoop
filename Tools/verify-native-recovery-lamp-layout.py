#!/usr/bin/env python3
"""Check exact, static native RecoveryPort and lamp roles. Never launches Sailwind."""
import argparse
import hashlib
import json
from pathlib import Path
import runpy
import struct
import sys

HERE = Path(__file__).resolve().parent
PORTS = runpy.run_path(str(HERE / "export-vanilla-recovery-ports.py"))
GAME = PORTS["shared"]
Assets, unpack, one, require = (GAME[key] for key in ("Assets", "unpack", "one", "require"))

NEW_HASHES = {
    "Managed/Assembly-CSharp.dll": "812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d",
    "globalgamemanagers": "ff186a01c3778da98ca4d714d2d9a121791aa596b2952521e019849629530717",
    "globalgamemanagers.assets": "6e3db89d5266eee7ee6808ad2a9995df5706abfd762cb1294cfdabff85e4e6df",
    "level24": "14b86e89a53e431dba255e63be6a9650f9f32f70e788678fd9f74cbfee39d0ad",
    "sharedassets1.assets": "4e998153631792491342d9e807c6874a852b52edbd21a44b805ae96e37bb932f",
    "sharedassets9.assets": "88390c25e0f7ec0ac4326f9cf8bd0473380c6674b39ab3f602b50545c13f6640",
    "sharedassets15.assets": "9c94098bf20b6afcaf417800b0c4699c7cd0bd2c7711919638ab36d61350d78f",
    "sharedassets24.assets": "1ba242675560cdb60cbad4d936cbc838e99cf65506fcff13ebc3d783b3197421",
}
PORT_SHA = {
    "27229928": "4a03a378ad51e8a58f72c3f2fcd0646bd2958ecc55b7ec2ea1ea07bdc0803c69",
    "27456040": "123eab6f0370cc2b6c31475998177d93a6f8ed571bfcae610dc536f46027fd65",
}
NEW_LAMP_ROLES = "e382289e0b65521f33267cd13ef768d7235868e2729bfc369df68bfe67f7a10b"
NEW_LAMP_LAYOUT = "f105e2e0218f79378cbf88769162524f4ab420abcd3af2c3d901e67741afadf2"
LIGHTS = {110, 111, 112, 113, 114, 133, 134}
CHIMES = {135, 136}
ROLE_IDS = {79} | LIGHTS | CHIMES

def sha(data):
    return hashlib.sha256(data).hexdigest()

def compact(value):
    return json.dumps(value, separators=(",", ":"), sort_keys=True, ensure_ascii=True).encode("ascii")

def lamp_rows(data, assets):
    import UnityPy
    level = assets.level
    external = {i + 1 for i, e in enumerate(level.externals)
                if Path(e.path).name == "globalgamemanagers.assets"}
    directories = []
    for obj in level.objects.values():
        if obj.type.name == "MonoBehaviour":
            raw = obj.get_raw_data()
            i, j = unpack("iq", raw, 16)
            if i in external and assets.script_names.get(j) == "PrefabsDirectory":
                directories.append(raw)
    require(len(directories) == 1, "expected one native prefab directory")
    raw, = directories
    count = one("i", raw, 32)
    require(count == 390, "unexpected size of prefab directory")
    rows = []
    for slot in range(count):
        i, j = unpack("iq", raw, 36 + 12 * slot)
        if not j:
            continue
        name = Path(level.externals[i - 1].path).name if i else level.name
        if name not in assets.files:
            assets.files[name] = UnityPy.load(str(data / name)).file
        go = assets.get(level, i, j)
        if go is None or go.type.name != "GameObject":
            require(slot not in ROLE_IDS, "missing expected native lamp prefab")
            continue
        components = list(assets.named_components(go))
        tags = [n for n, _, _ in components if n]
        if slot not in ROLE_IDS and not ({"ShipItemLampHook", "HangableItem"} & set(tags)):
            continue
        ids = [one("i", b, 32) for n, _, b in components if n == "SaveablePrefab"]
        expected = {"SaveablePrefab", "ShipItemLampHook"} if slot == 79 else {
            "SaveablePrefab", "HangableItem", "ShipItemLight" if slot in LIGHTS else "ShipItemHangable"}
        require(slot in ROLE_IDS and ids == [slot] and len(tags) == len(expected) and set(tags) == expected,
                f"unexpected native lamp role at prefab slot {slot}")
        cols = []
        for obj in assets.components(go):
            if obj.type.name.endswith("Collider"):
                c = obj.read_typetree()
                cols.append([obj.type.name, c["m_IsTrigger"], c["m_Enabled"]])
        require(cols == [["CapsuleCollider" if slot in CHIMES else "BoxCollider", False, True]],
                f"unexpected native lamp root collider at prefab slot {slot}")
        hang = next((b for n, _, b in components if n == "HangableItem"), b"")
        body = go.read()
        rows.append(dict(slot=slot, idx=ids, asset=name, pathID=j, name=body.m_Name, layer=body.m_Layer,
                         scripts=sorted([[n, len(r)] for n, _, r in components if n]),
                         colliders=cols, hangFields=hang[32:].hex().upper()))
    require({r["slot"] for r in rows} == ROLE_IDS, "native lamp roles incomplete")
    return rows

def compare_ports(data, build, pins):
    # Reuse the checked RecoveryPort extractor with process-local input hashes.
    # This never changes the legacy exporter or a runtime catalog.
    extract = PORTS["extract"]
    inputs = extract.__globals__["shared"]["FILES"]
    old_inputs = inputs.copy()
    for name in ("Managed/Assembly-CSharp.dll", "globalgamemanagers.assets", "level24"):
        inputs[name] = pins[name]
    try:
        actual = extract(data)
    finally:
        inputs.clear()
        inputs.update(old_inputs)
    previous = (HERE / "Fixtures" / "vanilla-recovery-ports.csv").read_bytes().replace(b"\r\n", b"\n")
    require(sha(previous) == PORT_SHA["27229928"], "old recovery fixture has changed")
    result = sha(actual)
    require(result == PORT_SHA[build], f"unexpected native RecoveryPort fixture: {result}")
    old_cols = [line.split(b",") for line in previous.splitlines()[1:]]
    new_cols = [line.split(b",") for line in actual.splitlines()[1:]]
    require([r[:1] + r[2:] for r in old_cols] == [r[:1] + r[2:] for r in new_cols],
            "native port-to-geometry changed")
    changed = sum(a[1] != b[1] for a, b in zip(old_cols, new_cols))
    require(changed == (30 if build == "27456040" else 0), "unexpected RecoveryPort object identity comparison")
    return result, changed

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data", type=Path, required=True, help="local installed Sailwind_Data directory")
    parser.add_argument("--build", required=True, choices=sorted(PORT_SHA))
    args = parser.parse_args()
    try:
        data, build = args.data, args.build
        pins = NEW_HASHES if build == "27456040" else {name: GAME["FILES"][name] for name in NEW_HASHES}
        for name, digest in pins.items():
            require(GAME["digest"](data / name) == digest, f"source hash mismatch for {build}: {name}")
        a = Assets(data)
        settings, = [o.read_typetree() for o in a.files["globalgamemanagers"].objects.values()
                     if o.type.name == "PlayerSettings"]
        require(settings["bundleVersion"] == ("1.0.3" if build == "27456040" else "1.0.2"), "unexpected game version")
        rows = lamp_rows(data, a)
        role = sha(compact([[r[k] for k in ("slot", "idx", "layer", "scripts", "colliders", "hangFields")] for r in rows]))
        layout = sha(compact(rows))
        if build == "27456040":
            require(role == NEW_LAMP_ROLES and layout == NEW_LAMP_LAYOUT, "unexpected pinned native lamp asset fingerprint")
        ports, changed = compare_ports(data, build, pins)
        print(f"Native {settings['bundleVersion']} / Steam {build}: 1 lamp socket + 9 occupants; lamp roles {role}")
        print(f"Lamp layout {layout}")
        print(f"RecoveryPort: 30 identical positions and rotations to 1.0.2; {changed} serialized IDs changed; CSV {ports}")
    except (ValueError, KeyError, OSError, ImportError, struct.error) as error:
        print("Static native fixture check failed: " + str(error), file=sys.stderr)
        return 1
    return 0

if __name__ == "__main__":
    sys.exit(main())
