#!/usr/bin/env python3
"""Verify the surveyed native 1.0.3 freight endpoints (read-only)."""
import argparse
import hashlib
import json
from pathlib import Path
import runpy
import struct
import sys

HERE = Path(__file__).resolve().parent
SURVEY = runpy.run_path(str(HERE / "export-vanilla-recovery-ports.py"))
GAME = SURVEY["shared"]
Assets, unpack, one, require = (GAME[n] for n in ("Assets", "unpack", "one", "require"))
PINS = {
    "Managed/Assembly-CSharp.dll": "812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d",
    "globalgamemanagers.assets": "6e3db89d5266eee7ee6808ad2a9995df5706abfd762cb1294cfdabff85e4e6df",
    "level24": "14b86e89a53e431dba255e63be6a9650f9f32f70e788678fd9f74cbfee39d0ad",
}
REGIONS = {0: 0, 22: 1, 23: 1, 24: 1, 25: 1}
# Existing 1.0.2 survey used by the server, not a berth or market center.
GOLD_ROCK_102 = (-43632.662, 2.515, -44079.317)

def extract(data):
    for name, digest in PINS.items():
        require(GAME["digest"](data / name) == digest, "unexpected Sailwind 1.0.3 source: " + name)
    a = Assets(data)
    scene = a.level
    external = {i + 1 for i, e in enumerate(scene.externals)
                if Path(e.path).name == "globalgamemanagers.assets"}

    def behaviours(name):
        for obj in scene.objects.values():
            if obj.type.name == "MonoBehaviour":
                raw = obj.get_raw_data()
                i, j = unpack("iq", raw, 16)
                if i in external and a.script_names.get(j) == name:
                    yield obj, raw

    ports = {}
    for obj, raw in behaviours("Port"):
        i = one("i", raw, 32)
        r = one("i", raw, GAME["str_end"](raw, 44) + 24)
        require(0 <= i <= 33 and 0 <= r < 4, "unexpected native Port fields")
        ports[obj.path_id] = (i, r)
    regions = dict(ports.values())
    require(len(ports) == 33 and set(regions) == set(range(34)) - {8} and
            all(regions[i] == r for i, r in REGIONS.items()),
            "native Gold Rock or Lagoon mission currency changed")
    rows = {}
    for obj, raw in behaviours("PortDude"):
        require(len(raw) == 56, "unexpected PortDude serialized layout")
        i, j = unpack("iq", raw, 32)  # Native PortDude.port, registered by Awake.
        if i != 0 or j not in ports:
            continue
        endpoint, region = ports[j]
        if endpoint not in REGIONS:
            continue
        go = a.get(scene, *unpack("iq", raw, 0))
        components = list(a.components(go))
        transform, = [c for c in components if c.type.name == "Transform"]
        if not one("I", raw, 12) or not SURVEY["active_ancestry"](a, transform):
            continue
        shapes = [c.read_typetree() for c in components if c.type.name == "SphereCollider"]
        require(len(shapes) == 1 and endpoint not in rows, f"ambiguous native hand-in trigger: {endpoint}")
        shape, = shapes
        pos, q, scale = a.world_transform(transform)
        require(max(scale) == min(scale) and shape["m_Enabled"] and shape["m_IsTrigger"],
                "unexpected native hand-in collider")
        center = GAME["add"](pos, GAME["rotate"](q, GAME["mul"](scale, tuple(shape["m_Center"][axis] for axis in "xyz"))))
        radius = shape["m_Radius"] * scale[0]
        require(radius == 1.5, "unexpected native freight trigger radius")
        if endpoint == 0:
            # The prior fixture was recorded to millimetres, not as the raw
            # transform. At this world offset the derived Vector3 can differ
            # by one float ULP; keep the prior server center and radii intact.
            require(tuple(round(v, 3) for v in center) == GOLD_ROCK_102,
                    "Gold Rock's center does not match the recorded millimetre survey")
        rows[endpoint] = dict(port=endpoint, region=region, portDude=obj.path_id, center=center, radius=radius)
    require(set(rows) == set(REGIONS), "missing active mission hand-in endpoints")
    return [rows[k] for k in sorted(rows)]

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data", type=Path, required=True, help="local pinned Sailwind_Data directory")
    args = parser.parse_args()
    try:
        rows = extract(args.data)
        compact = json.dumps(rows, sort_keys=True, separators=(",", ":"), allow_nan=False)
        print(f"Native 1.0.3 mission endpoints SHA-256 {hashlib.sha256(compact.encode('ascii')).hexdigest()}")
        print(compact)
    except (ValueError, KeyError, OSError, ImportError, struct.error) as error:
        print("Native mission scene check failed: " + str(error), file=sys.stderr)
        return 1
    return 0

if __name__ == "__main__":
    sys.exit(main())
