#!/usr/bin/env python3
"""Read-only, build-pinned static proof for a small native compass shelf pilot.

This tool does not authorize or enable a purchase. Geometry and pricing facts
still need an isolated live parity check of ShopArea/Shopkeeper, FX and retail
reputation before they may become server authority. It exports no Unity assets.
"""
import argparse
from collections import defaultdict
from dataclasses import dataclass
import hashlib
import json
import math
from pathlib import Path
import runpy
import struct
import subprocess
import sys

HERE = Path(__file__).resolve().parent
S = runpy.run_path(str(HERE / "export-vanilla-cargo-catalog.py"))
Assets, unpack, one, require = (S[n] for n in ("Assets", "unpack", "one", "require"))
add, mul, rotate, xyz = (S[n] for n in ("add", "mul", "rotate", "xyz"))

PILOT_PREFABS = {80, 81, 82}
MIN_CLEARANCE = .02  # keep touching geometry out of the acceptance fixture
EXPECTED = "ec65b3308a1d591b50dd2070d623f05f14099f1175d893c14021070620bb5ae1"

def sub(a, b):
    return tuple(x - y for x, y in zip(a, b))

def norm(v):
    return math.sqrt(sum(x * x for x in v))

def f32(n):
    return struct.unpack("<f", struct.pack("<f", n))[0]

def native_compass_price(base_value, multiplier, level, fx):
    """Native normal unsold non-bulk/non-food purchase, at a known retail level."""
    require(isinstance(level, int) and 0 <= level <= 10, "invalid native retail level")
    require(base_value > 0 and math.isfinite(multiplier) and multiplier > 0 and
            math.isfinite(fx) and fx > 0, "missing native price inputs")
    raw = f32(f32(base_value) * f32(multiplier))
    discount = f32(f32(.05) * level)
    discounted = f32(raw - f32(raw * discount))
    # GetPrice and GetBuyPriceInCurrency independently use Mathf.RoundToInt.
    return round(f32(f32(round(discounted)) * f32(fx)))

@dataclass(frozen=True)
class Shape:
    center: tuple
    q: tuple
    size: tuple
    radius: float
    layer: int

    def depth(self, world):
        """Depth in a convex trigger; negative means outside."""
        if self.radius:
            return self.radius - norm(sub(world, self.center))
        x, y, z, w = self.q
        loc = rotate((-x, -y, -z, w), sub(world, self.center))
        distances = tuple(h - abs(a) for a, h in zip(loc, self.size))
        return min(distances) if min(distances) >= 0 else -norm(tuple(min(0, d) for d in distances))

def self_test():
    require(native_compass_price(21, .5, 0, 1.25) == 12, "two native ties-to-even rounds")
    require(native_compass_price(120, 1.25, 4, .75) == 90, "retail then currency conversion")
    turn = (0., math.sqrt(.5), 0., math.sqrt(.5))
    box = Shape((10., 0., 0.), turn, (2., .5, 1.), 0., 2)
    require(box.depth((10., 0., 1.5)) > .49 and box.depth((11.5, 0., 0.)) < -.49,
            "use the oriented box, not its world axis-aligned bounds")
    sphere = Shape((3., 1., 0.), (0., 0., 0., 1.), (), 2., 0)
    require(sphere.depth((4.25, 1., 0.)) == .75 and sphere.depth((5.25, 1., 0.)) == -.25,
            "use the sphere's actual surface")

def transform(a, go):
    t, = [c for c in a.components(go) if c.type.name == "Transform"]
    return t

def exact_transform(a, t, require_uniform=False):
    """The shared transform helper is exact for positive uniform ancestor scales."""
    ancestors = set()
    p = t
    while p is not None:
        key = (p.assets_file.name, p.path_id)
        require(key not in ancestors, "cyclic transform")
        ancestors.add(key)
        local = p.read()
        scale = xyz(local.m_LocalScale)
        require(min(scale) > 0 and (p is t and not require_uniform or max(scale) - min(scale) <= 1e-6),
                "cannot prove a sheared or mirrored transform")
        p = a.resolve(p.assets_file, local.m_Father)
    return a.world_transform(t)

def get_shape(a, go, runtime_layer=None, spawn=None):
    cols = [c for c in a.components(go) if c.type.name.endswith("Collider")]
    require(len(cols) == 1, "expected one native root collider")
    col, = cols
    data = col.read_typetree()
    require(col.type.name in {"BoxCollider", "SphereCollider"} and data["m_Enabled"] and
            (spawn is not None or data["m_IsTrigger"]), "unsupported collider")
    t = transform(a, go)
    if spawn is None:
        pos, q, scale = exact_transform(a, t)
    else:
        pos, q = spawn
        scale = xyz(t.read().m_LocalScale)
        require(min(scale) > 0, "unsupported prefab scale")
    center = add(pos, rotate(q, mul(tuple(data["m_Center"][axis] for axis in "xyz"), scale)))
    layer = go.read().m_Layer if runtime_layer is None else runtime_layer
    if col.type.name == "SphereCollider":
        return Shape(center, q, (), max(scale) * data["m_Radius"], layer)
    return Shape(center, q, tuple(.5 * k * data["m_Size"][axis] for axis, k in zip("xyz", scale)), 0., layer)

def load_static(a, path, unitypy):
    groups = defaultdict(list)
    inputs = []
    for file in sorted(path.glob("level*")):
        if not file.name[5:].isdigit():
            continue
        f = unitypy.load(str(file)).file
        inputs.append(file.name)
        scripts = {i + 1 for i, e in enumerate(f.externals)
                   if Path(e.path).name == "globalgamemanagers.assets"}
        for obj in f.objects.values():
            if obj.type.name != "MonoBehaviour":
                continue
            raw = obj.get_raw_data()
            i, j = unpack("iq", raw, 16)
            n = a.script_names.get(j)
            if i in scripts and n in {"Region", "ShopArea", "Shopkeeper", "ShopItemSpawner"}:
                go = a.get(f, *unpack("iq", raw, 0))
                groups[n].append((file.name, obj.path_id, f, go, raw))
    return groups, inputs

# The current build is independently pinned; the older audit remains reproducible.
BUILD104 = "27491577"
PINS104 = {
    "Managed/Assembly-CSharp.dll": "60ba92ab8ef83293a3b77a8f859f24c60bce1a3d9c2fcec29068c61f21e85706",
    "globalgamemanagers": "57a656e1fc95b235e2058b74dd82a310cd408bd0b0dff8a7aa136beba22dca40",
    "globalgamemanagers.assets": "3fe300a6466e58c3f89aed7ec2c83501df81356364490d511c8321cf03355b8a",
    "level24": "e33ed83881a4b80dd655e02f15930fbb6b1a9df382a37971d2c23e46a8543b55",
}
# Server port index and canonical native scene name are not native Region indices.
PORTS104 = {3: (2, "island 3 A Neverdin"), 15: (15, "island 15 M (Fort)"),
            20: (6, "island 20 A (Oasis)"), 21: (18, "island 21 M (siren song)"),
            25: (21, "island 25 (chronos)")}
REVIEWED104 = (355, 1082, 1107, 1482, 1589, 1754)
BINDINGS104 = HERE.parent / "WorldServer" / "Data" / "vanilla-compass-shelf-offers-27491577.csv"
TABLE104 = "b68aba4d89a9f14d287c8308441bc5e5a4622b6ab81485d1b0716d55da9d4dfe"
SOURCE104 = "de242eb8a0261551cfe299c63f8afcc470a39f68454ade7846a16604120d5acb"
EXPECTED104 = "31c0d4970bc99feff22f11e5f1aad526c112bd89c8a6e9757040dc1f51a55cd9"

# 1.0.5 audit provenance, not a join/version gate. The same compact rows may be
# shared only after reproving their current physical, economic and native IL contract.
BUILD105 = "27539301"
PINS105 = {
    "Managed/Assembly-CSharp.dll": "3721a35947d2ea75803a34d3e8f02a723e85bbd7ee191a3f7c19af2fccffeb71",
    "globalgamemanagers": "21887e0a8fbf56131fc0e1f28e2dbabed3af107098b0b9d7391e4d4f99d6ae22",
    "globalgamemanagers.assets": "7d17e6e7f7a49c5d78c42a824769daf6f30e2bb1981a2c6c6a13a07a5acf674e",
    "level24": "4c058181f8c1d522cb0fce52752f95d1cf779bbb8f633c8f06b402d7bf4f3871",
}
EXPECTED105 = "a4b6c53f9c74b49e18ba92983f18285c4f8bac48c7ee7c3896a0159fa4d68723"
GEOMETRY = "b639a8d92a3c42611c05f314f007013ba2eb6ef90cf54099bef8506eeb18aefd"
SHELF_IL = "75a2d715d6cb123de47b810be4dac9c6254674d20cf8698731bdca0cc83e2053"
CONTRACT_FILE = HERE.parent / "WorldServer" / "Data" / "vanilla-compass-shelf-contract-v1.txt"

def sha(blob):
    return hashlib.sha256(blob).hexdigest()

def active_component(a, entry):
    _, _, _, go, raw = entry
    require(raw[12:16] == bytes((1, 0, 0, 0)), "disabled native component")
    t, seen = transform(a, go), set()
    while t is not None:
        key = (t.assets_file.name, t.path_id)
        require(key not in seen and len(seen) < 32, "invalid scene ancestry")
        seen.add(key)
        local = t.read()
        owner = a.resolve(t.assets_file, local.m_GameObject)
        require(owner is not None and owner.read().m_IsActive, "inactive native shop component")
        parent = a.resolve(t.assets_file, local.m_Father)
        require(parent is not None or local.m_Father.m_PathID == 0, "unresolved native scene ancestry")
        t = parent

def verify_physical_index(a, data, spawners, unitypy, expected):
    # Derive EVERY spawner's current native prefab and world coordinates before
    # classifying candidates. Looking up the old prefab first can miss a newly
    # added or replaced compass or an ambiguous colocated shelf.
    rows, prefabs = [], {}
    for scene, spawner, file, go, raw in spawners:
        require(len(raw) == 64, "unknown native shop spawner layout")
        fd, pid = unpack("iq", raw, 32)
        require(0 < fd <= len(file.externals), "missing shop prefab")
        source = Path(file.externals[fd - 1].path).name
        key = (source, pid)
        if key not in prefabs:
            if source not in a.files:
                a.files[source] = unitypy.load(str(data / source)).file
            item = a.get(file, fd, pid)
            values = [one("i", body, 32) for kind, _, body in a.named_components(item) if kind == "SaveablePrefab"]
            require(len(values) == 1, "shop item lacks an unambiguous save identity")
            prefabs[key] = values[0]
        pos, _, _ = a.world_transform(transform(a, go))
        rows.append((int(scene[5:]), spawner, prefabs[key], *pos))
    actual = "".join("%d,%d,%d,%.4f,%.4f,%.4f\n" % r for r in sorted(rows)).encode("ascii")
    require(actual == expected, "audited physical shelf index changed; requalify site IDs and coordinates")

def verify_shelf_code(data, cecil):
    if cecil is None:
        cecil = data.parent / "BepInEx" / "core" / "Mono.Cecil.dll"
    result = subprocess.run(["pwsh", "-NoProfile", "-File", str(HERE / "Test-NativeCommerceContracts.ps1"),
                             "-GameAssembly", str(data / "Managed" / "Assembly-CSharp.dll"),
                             "-CecilPath", str(cecil), "-Only", "Shelf"],
                            capture_output=True, text=True)
    require(result.returncode == 0 and ("compass-shelf: " + SHELF_IL) in result.stdout.splitlines(),
            "compass price/shop managed rules changed or could not be inspected: " + result.stderr[:240])

def compact_bindings(record):
    rows = record["Slots"]
    require(tuple(r["Slot"] for r in rows) == REVIEWED104, "new or missing site requires review")
    lines = ["site,scene,spawner,area,keeper,regionScene,region,prefab,port,currency,baseValue,multiplier,qx,qy,qz,qw,sceneName"]
    for row in rows:
        port, scene_name = PORTS104[row["Scene"]]
        mult = struct.unpack("<f", struct.pack("<I", row["MultiplierBits"]))[0]
        num = lambda n: format(f32(n) if n != 0 else 0, ".9g")
        fields = [row[k] for k in ("Slot", "Scene", "Spawner", "ShopArea", "Shopkeeper", "RegionScene", "Region", "Prefab")]
        fields += [port, row["Currency"], row["BaseValue"], num(mult), *map(num, row["Rotation"]), scene_name]
        lines.append(",".join(map(str, fields)))
    return "\n".join(lines) + "\n"

def verify(data, build=None):
    qualified = build in (BUILD104, BUILD105, "contract")
    structural = build in (BUILD105, "contract")
    import UnityPy
    pins = PINS105 if build == BUILD105 else PINS104 if build == BUILD104 else S["FILES"]
    for name in ("Managed/Assembly-CSharp.dll", "globalgamemanagers", "globalgamemanagers.assets", "level24"):
        require(build == "contract" or S["digest"](data / name) == pins[name], "unsupported native data: " + name)
    a = Assets(data)
    if qualified:
        settings, = [o.read_typetree() for o in a.files["globalgamemanagers"].objects.values()
                     if o.type.name == "BuildSettings"]
        for index, (_, label) in PORTS104.items():
            require(Path(settings["scenes"][index]).stem == label, "incorrect native scene-to-port binding")
    scene, inputs = load_static(a, data, UnityPy)
    require({k: len(v) for k, v in scene.items()} ==
            {"Region": 8, "ShopArea": 165, "Shopkeeper": 165, "ShopItemSpawner": 2660}, "unexpected native layout")
    physics, = [o.read_typetree() for o in a.files["globalgamemanagers"].objects.values()
                if o.type.name == "PhysicsManager"]
    matrix = physics["m_LayerCollisionMatrix"]
    require(len(matrix) == 32, "unsupported native collision matrix")

    def collides(x, y):
        return bool((matrix[x.layer] >> y.layer) & 1 and (matrix[y.layer] >> x.layer) & 1)

    index_path = HERE.parent / "WorldServer" / "Data" / "vanilla-shelves.csv"
    index_bytes = index_path.read_bytes().replace(b"\r\n", b"\n")
    require(sha(index_bytes) == GEOMETRY, "shelf index has changed")
    if structural:
        verify_physical_index(a, data, scene["ShopItemSpawner"], UnityPy, index_bytes)
    slots, locations = {}, defaultdict(list)
    for slot, line in enumerate(index_bytes.decode("ascii").splitlines(), 1):
        scene_id, path_id, prefab, *pos = line.split(",")
        key = ("level" + scene_id, int(path_id))
        slots[key] = (slot, int(prefab), tuple(map(float, pos)))
        locations[int(prefab)].append((key, slots[key][2]))

    regions = []
    for sn, obj, _, go, raw in scene["Region"]:
        if not any(c.type.name.endswith("Collider") for c in a.components(go)):
            continue  # native RegionBlender has no shape / no trigger
        require(len(raw) == 148, "unexpected Region layout")
        regions.append((sn, obj, one("i", raw, 32), get_shape(a, go)))

    # ShopArea.Awake sets layer 2, including serialized layer-0 zones.
    areas, keepers, unproven = defaultdict(list), defaultdict(list), set()
    for kind, by_scene in (("ShopArea", areas), ("Shopkeeper", keepers)):
        for sn, obj, file, go, raw in scene[kind]:
            try:
                shape = get_shape(a, go, 2 if kind == "ShopArea" else None)
                require((shape.radius > 0) == (kind == "Shopkeeper"), "unrecognized shop collider")
                by_scene[sn].append((obj, shape, file, raw))
            except ValueError:
                # An unknown neighboring trigger could win an otherwise plausible assignment.
                unproven.add(sn)

    require(not unproven, "unproved shop trigger geometry: " + ", ".join(sorted(unproven)))
    all_areas = [(sn, *row) for sn, shapes in areas.items() for row in shapes]
    all_keepers = [(sn, *row) for sn, shapes in keepers.items() for row in shapes]
    objects = {(entry[0], entry[1]): entry for group in scene.values() for entry in group}
    candidate_inputs = set(inputs)
    considered = 0
    rejected, rows = [], []
    for sn, spawner, file, go, raw in scene["ShopItemSpawner"]:
        key = (sn, spawner)
        slot, prefab, anchor = slots[key]
        if prefab not in PILOT_PREFABS:
            continue
        considered += 1
        try:
            require(len(raw) == 64, "unknown native spawner layout")
            pos, q, _ = exact_transform(a, transform(a, go), require_uniform=True)
            require(norm(sub(pos, anchor)) < .001, "native shelf anchor changed")
            require(not any(other != key and abs(ap[1] - anchor[1]) < .02 and
                        math.hypot(ap[0] - anchor[0], ap[2] - anchor[2]) < .08
                        for other, ap in locations[prefab]), "same-prefab shelf slots are too close")
            fd, pid = unpack("iq", raw, 32)
            require(0 < fd <= len(file.externals), "missing prefab link")
            source = Path(file.externals[fd - 1].path).name
            if source not in a.files:
                a.files[source] = UnityPy.load(str(data / source)).file
            candidate_inputs.add(source)
            item = a.get(file, fd, pid)
            props = {k: r for k, _, r in a.named_components(item)}
            require(set(props) == {"SaveablePrefab", "ShipItemCompass"} and
                    one("i", props["SaveablePrefab"], 32) == prefab, "not a plain compass prefab")
            attrs = props["ShipItemCompass"]
            offset = S["item_value_offset"](attrs)
            value = one("i", attrs, offset)
            category = one("i", attrs, S["str_end"](attrs, offset + 4))
            price_bits = one("I", raw, 48)
            multiplier = one("f", raw, 48)
            require(category == 3 and value == 120 and 0 < multiplier <= 5, "unexpected native compass terms")
            item_box = get_shape(a, item, spawn=(pos, q))
            require(not item_box.radius, "cannot bound the item box")
            r = norm(item_box.size)
            area_matches = [v for v in all_areas if collides(v[2], item_box) and
                            v[2].depth(item_box.center) >= -r - MIN_CLEARANCE]
            require(len(area_matches) == 1 and area_matches[0][0] == sn and
                    area_matches[0][2].depth(item_box.center) > r + MIN_CLEARANCE, "cannot prove one exclusive item shop")
            _, area_id, area, _, _ = area_matches[0]
            keeper_matches = [v for v in all_keepers if collides(area, v[2]) and
                              area.depth(v[2].center) >= -v[2].radius - MIN_CLEARANCE]
            require(len(keeper_matches) == 1 and keeper_matches[0][0] == sn, "shop keeper registration is ambiguous")
            _, keeper_id, keeper, kfile, kraw = keeper_matches[0]
            require(area.depth(keeper.center) > -keeper.radius + MIN_CLEARANCE, "shop/keeper only touch")
            require(sum(collides(box, keeper) and box.depth(keeper.center) >= -keeper.radius - MIN_CLEARANCE
                        for _, _, box, _, _ in all_areas) == 1, "keeper can register another shop")
            # Shopkeeper.Start gets homePos from a serialized local Transform.
            require(len(kraw) == 80, "unexpected keeper layout")
            home = a.get(kfile, *unpack("iq", kraw, 68))
            require(home is not None and home.type.name == "Transform", "keeper home cannot be audited")
            hpos, _, _ = exact_transform(a, home)
            # Conservative envelope of the native direct walk between the two positions.
            mid = tuple((start + end) / 2 for start, end in zip(keeper.center, hpos))
            sweep = norm(sub(keeper.center, hpos)) / 2 + keeper.radius + MIN_CLEARANCE
            reg = [(rn, rid, coin, trigger) for rn, rid, coin, trigger in regions if collides(trigger, keeper) and
                   trigger.depth(mid) >= -sweep]
            require(len(reg) == 1, "keeper has more than one possible native region")
            rn, rid, currency, trigger = reg[0]
            require(0 <= currency <= 3 and trigger.depth(keeper.center) > keeper.radius + MIN_CLEARANCE and
                    trigger.depth(hpos) > keeper.radius + MIN_CLEARANCE, "keeper region is not stable at both positions")
            if structural:
                for key in ((sn, spawner), (sn, area_id), (sn, keeper_id), (rn, rid)):
                    active_component(a, objects[key])
                require(item.read().m_IsActive and attrs[12] == 1 and props["SaveablePrefab"][12] == 1 and
                        len(attrs) == 280 and unpack("ff", attrs, S["str_end"](attrs, offset + 4) + 84) == (0., 0.),
                        "unexpected compass initial state")
            if qualified:
                require(raw[44:48] == bytes(4) and raw[52:64] == bytes(12),
                        "changed native compass spawner policy")
            rows.append(dict(Slot=slot, Prefab=prefab, Scene=int(sn[5:]), Spawner=spawner,
                             ShopArea=area_id, Shopkeeper=keeper_id, RegionScene=int(rn[5:]), Region=rid,
                             Currency=currency, BaseValue=value, MultiplierBits=price_bits,
                             RawAtLevel0=native_compass_price(value, multiplier, 0, 1.),
                             RawAtLevel10=native_compass_price(value, multiplier, 10, 1.)))
            if qualified:
                # The serialized spawner policy, native item state and orientation are
                # part of the reviewed build, not inferred from a similar item name.
                rows[-1]["Rotation"] = [f32(n) for n in q]
        except ValueError as error:
            rejected.append(dict(Slot=slot, Reason=str(error)))
            continue  # unproved slots stay outside the pilot
    require(considered == 14 and considered == len(rejected) + len(rows), "compass pilot missing")
    return dict(GameBuild=build if qualified else S["BUILD"], StaticOnly=True, ReviewedSlots=considered,
                RejectedSlots=sorted(rejected, key=lambda x: x["Slot"]),
                DataHashes={n: S["digest"](data / n) for n in
                            sorted(candidate_inputs | {"Managed/Assembly-CSharp.dll", "globalgamemanagers",
                                                       "globalgamemanagers.assets"})},
                Slots=sorted(rows, key=lambda x: x["Slot"]))

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data", type=Path, help="directory containing the local installed Sailwind_Data files")
    parser.add_argument("--self-test", action="store_true", help="run geometric and native rounding tests only")
    parser.add_argument("--verify", action="store_true", help="require the reviewed static manifest fingerprint")
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--check-bindings104", action="store_true", help="compare generated 1.0.4 offer data to the embedded table")
    group.add_argument("--emit-bindings104", action="store_true", help="print the verified 1.0.4 CSV (no file modifications)")
    group.add_argument("--check-bindings105", action="store_true", help="verify exact 1.0.5 provenance and structural shelf contract")
    group.add_argument("--check-shelf-contract", action="store_true", help="check the same restricted domain on a candidate patch, without a version gate")
    parser.add_argument("--cecil", type=Path, help="local Mono.Cecil.dll (default: BepInEx/core beside Sailwind_Data)")
    args = parser.parse_args()
    try:
        self_test()
        if args.self_test:
            print("Static shelf geometry and pricing checks passed")
            return 0
        require(args.data is not None, "pass --data with the local Sailwind_Data path")
        is104 = args.check_bindings104 or args.emit_bindings104
        structural = args.check_shelf_contract or args.check_bindings105
        mode = BUILD105 if args.check_bindings105 else "contract" if args.check_shelf_contract else BUILD104 if is104 else None
        record = verify(args.data, mode)
        compact = json.dumps(record, sort_keys=True, separators=(",", ":"), allow_nan=False).encode("ascii")
        digest = hashlib.sha256(compact).hexdigest()
        expected = EXPECTED105 if args.check_bindings105 else EXPECTED104 if is104 else EXPECTED
        if (args.verify and not args.check_shelf_contract) or is104 or args.check_bindings105:
            require(digest == expected, "native shelf pilot fingerprint mismatch")
        if structural:
            content = compact_bindings(record)
            require(BINDINGS104.read_text(encoding="ascii") == content and sha(content.encode("ascii")) == TABLE104,
                    "compiled merchant and pricing rows disagree with local assets")
            verify_shelf_code(args.data, args.cecil)
            spec = f"compass-shelf-contract-v1\n{GEOMETRY}\n{TABLE104}\n{SHELF_IL}\n"
            require(CONTRACT_FILE.read_text(encoding="ascii") == spec, "compiled structural compass specification disagrees with local game")
            proof = sha(spec.encode("ascii"))
            print(f"Verified 2660 physical anchors and {len(record['Slots'])} active merchant bindings; "
                  f"{len(record['RejectedSlots'])} ambiguous sites excluded. Shelf contract {proof}.")
            if args.check_bindings105:
                print(f"Steam build {BUILD105} static audit {digest}.")
            return 0
        if is104:
            content = compact_bindings(record)
            table_pin = hashlib.sha256(content.encode("ascii")).hexdigest()
            require(table_pin == TABLE104 and
                    hashlib.sha256(f"native-compass-104-v1\n{digest}\n{table_pin}\n".encode("ascii")).hexdigest() == SOURCE104,
                    "1.0.4 compact offer provenance mismatch")
            if args.emit_bindings104:
                print(content, end="")
            else:
                require(BINDINGS104.read_text(encoding="ascii") == content, "1.0.4 shelf binding table is stale")
                print(f"Verified {len(record['Slots'])} compass shelf bindings; {len(record['RejectedSlots'])} excluded ({digest}).")
            return 0
        record["ManifestSha256"] = digest
        record["FingerprintMatches"] = digest == EXPECTED
        print(json.dumps(record, indent=2, sort_keys=True))
    except (ValueError, KeyError, OSError, ImportError, struct.error) as error:
        print("Static shelf verification failed: " + str(error), file=sys.stderr)
        return 1
    return 0

if __name__ == "__main__":
    sys.exit(main())
