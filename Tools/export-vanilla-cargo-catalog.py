#!/usr/bin/env python3
"""Export factual market inputs from a supported, locally installed Steam copy.

Requires UnityPy 1.25.4. The extractor reads data only, never starts Unity.
Do not distribute extracted assets. Catalog output contains numeric facts only.
"""

import argparse
import hashlib
import json
import math
from pathlib import Path
import re
import struct
import sys

BUILD = "27229928"
FILES = {
    "Managed/Assembly-CSharp.dll": "218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4",
    "globalgamemanagers": "e67fc2a7a768873202bf4a3a91e1125db17a614477080a2e058b51ee99763090",
    "sharedassets3.assets": "6582b00fb0f3735224f1aa01cd97965a832c3d7ea7dd34ac92f1a0c7ba480ceb",
    "sharedassets9.assets": "b852552d20da268a4cfde387dc6e1b5ce6bbc4339197c90d4c11abc9770881fa",
    "sharedassets12.assets": "acaea9d16fc5973d411ba3564d40264d0d83432fd0750d68238f76b3a465a4ec",
    "sharedassets13.assets": "6500612553ec6e12038e90a049884d97e424ceff19d78e16b54a9fa75cac74aa",
    "sharedassets15.assets": "688676a384c33fb398d8c11a55abcc22c683350b9bdfa59d0a6d5f9e569bb279",
    "sharedassets16.assets": "2e306b0aa812589e105d72c8f8293664c824104937784631f86f147276a6d6a2",
    "sharedassets18.assets": "61f047db86c4b7331876b0137456480fd482565a0975a33946e033c7c85964c3",
    "sharedassets19.assets": "f4e048c8996a35934029a0da6c714fd1db2457f0527221b2994a8ea21858bdea",
    "sharedassets10.assets": "c1e7513dd30002c2acf304810d4b04816d949413de538146224caf3a35691dc0",
    "level24": "d99ee3a127a404d7e455806a1ebdbac9806ea47af3f497fff3e8c30185094508",
    "globalgamemanagers.assets": "b47b489be66e056e1e9ac2f53cebd46cf5f6bc247b8119c83c89c80266652bb4",
    "sharedassets24.assets": "d9d9dfbd3b8c752f4d34f280f02e982468648d549bb0e7acda02f76db86683cc",
    "sharedassets1.assets": "45fc8bb4d1a781c38d0598a070356b13a88c0aa7227b9fdba6fabb9afb8fff4c",
}
# Exact Steam 27456040 inputs. An audit export deliberately cannot activate a world.
AUDIT_103_FILES = {
    "Managed/Assembly-CSharp.dll": "812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d",
    "globalgamemanagers": "ff186a01c3778da98ca4d714d2d9a121791aa596b2952521e019849629530717",
    "sharedassets3.assets": "c600361ae927f33e260b7bc1da4f53528a61d7d01bd0133fdc1fdc49568233bd",
    "sharedassets9.assets": "88390c25e0f7ec0ac4326f9cf8bd0473380c6674b39ab3f602b50545c13f6640",
    "sharedassets12.assets": "69f531f9906eb1aeadaa1cb01b588f02ed34bd593efb6847bc98870202af92e7",
    "sharedassets13.assets": "dbf25fe2ce8cd19dcf15cc275451ee1e706e7e701bf6252a129e1b4339f977a0",
    "sharedassets15.assets": "9c94098bf20b6afcaf417800b0c4699c7cd0bd2c7711919638ab36d61350d78f",
    "sharedassets16.assets": "e56f7199c95c347c4d9fdcd0354ffb67b8a965c612e247c486b18f38ec5ea687",
    "sharedassets18.assets": "6e0c7a081d79babbe70841a819f7e77d36a31f365073639e9172fac07bba067c",
    "sharedassets19.assets": "33580baed43280da06618d6cfc12b15b5d25886a16528f81672caeeadfeefe68",
    "sharedassets10.assets": "ffa74d286858726d3106a2e4c04d379a338b9554a911f33ce9eee707e4834204",
    "level24": "14b86e89a53e431dba255e63be6a9650f9f32f70e788678fd9f74cbfee39d0ad",
    "globalgamemanagers.assets": "6e3db89d5266eee7ee6808ad2a9995df5706abfd762cb1294cfdabff85e4e6df",
    "sharedassets24.assets": "1ba242675560cdb60cbad4d936cbc838e99cf65506fcff13ebc3d783b3197421",
    "sharedassets1.assets": "4e998153631792491342d9e807c6874a852b52edbd21a44b805ae96e37bb932f",
}
AUDIT_BUILD = "27456040"
# Independently surveyed Steam 27660374. The serialized market layout was
# decoded and compared, not inferred from equal files (all 15 digests differ).
AUDIT_107_BUILD = "27660374"
AUDIT_107_FILES = {
    "Managed/Assembly-CSharp.dll": "87d95676a47e1f31361f7ef46d9e319f38a00dfef46e77ca9768260d2c96cde8",
    "globalgamemanagers": "7395ccbc74471ebbf79f2cf5ab98a9a080cce365244716e75a74d232329d6361",
    "sharedassets3.assets": "b3028abb4617cd7098ec6d070c01a9112452a66778ed804dc22343877473b98f",
    "sharedassets9.assets": "96ebd36b60f67daf6275f13f65083fed7db0b21217badae9a553da31d513c08b",
    "sharedassets12.assets": "f69d2a6d2f5c606496fd9979b2d305952f4c9c71cd9ec5adf4f5234c12d067c4",
    "sharedassets13.assets": "c5d57320d47651d9c7bf6a75f0db5adb6fa285eba16e2e986386ae4f3b583540",
    "sharedassets15.assets": "f125a56ee59312031d1044a06df58975d633da7d988a2796c534044ded1a33f9",
    "sharedassets16.assets": "08a0b163a23bb15f65bfd041662d1f578e3bf2faf22f98e5cab9083f38e01e6f",
    "sharedassets18.assets": "6215450362f09ccb69d2d9e55c89aeed8c95041c826d40137e25876c1b6b5dc5",
    "sharedassets19.assets": "6f1124ac2ccf89556640682f51992f039e1cd73a62ec8358c85c557b7995545a",
    "sharedassets10.assets": "9cd9ac30e858b6882790e6348d0ebb0cd31b823b17f303c612c93922146f0c71",
    "level24": "ed1cc123b304a87374b3c677d29687e5a628aabe59af7e700042fee3d2f28f45",
    "globalgamemanagers.assets": "5e590e36e826366c436f0c3e15e97928c89a2686fd4ba99500318958be74b16b",
    "sharedassets24.assets": "caa22d273e04da2e74a2197c16f5d5a265807280519d376984913e948ae0472a",
    "sharedassets1.assets": "ea7e13ab7d8805d0365e5e66ece379c53d39ec6972d58470ef1e9fa409e0561e",
}
AUDITS = {AUDIT_BUILD: ("1.0.3", AUDIT_103_FILES), AUDIT_107_BUILD: ("1.0.7", AUDIT_107_FILES)}
AUDIT_FORMAT = "SailwindCargoAssetAuditV1"
PORTABLE_ITEM_TYPES = {"ShipItem", "ShipItemCrate", "ShipItemBottle", "ShipItemSalt"}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def unpack(fmt, data, offset):
    return struct.unpack_from("<" + fmt, data, offset)


def one(fmt, data, offset):
    return unpack(fmt, data, offset)[0]


def str_end(data, offset):
    n = one("i", data, offset)
    require(0 <= n <= 1024 and offset + 4 + n <= len(data), "invalid string field")
    return offset + 4 + (n + 3) // 4 * 4


def item_value_offset(data):
    # GoPointerButton serializes two strings before inherited PickupableItem/ShipItem fields.
    return 124 + str_end(data, str_end(data, 32)) - 40


def add(a, b):
    return tuple(x + y for x, y in zip(a, b))


def mul(a, b):
    return tuple(x * y for x, y in zip(a, b))


def qmul(q, r):
    x, y, z, w = q
    a, b, c, d = r
    return (w * a + x * d + y * c - z * b, w * b - x * c + y * d + z * a,
            w * c + x * b - y * a + z * d, w * d - x * a - y * b - z * c)


def rotate(q, v):
    x, y, z, w = q
    return qmul(qmul(q, (*v, 0.0)), (-x, -y, -z, w))[:3]


def xyz(v):
    return (v.x, v.y, v.z)


class Assets:
    def __init__(self, path, source_hashes=FILES):
        import UnityPy
        require(UnityPy.__version__ == "1.25.4", "use UnityPy==1.25.4")
        # Only the required metadata and prefab files; UnityPy does not run game code.
        self.env = UnityPy.load(*(str(path / k) for k in source_hashes if "/" not in k))
        self.files = {f.name: f for f in self.env.files.values()}
        self.level = self.files["level24"]
        self.script_names = {x.path_id: x.read().m_Name
                             for x in self.files["globalgamemanagers.assets"].objects.values()
                             if x.type.name == "MonoScript"}

    def get(self, file, file_id, path_id):
        if not path_id:
            return None
        if file_id:
            require(0 < file_id <= len(file.externals), "invalid file pointer")
            name = Path(file.externals[file_id - 1].path).name
            # Auxiliary procedural/UI models are not market sources.
            if name not in self.files:
                return None
            file = self.files[name]
        obj = file.objects.get(path_id)
        require(obj is not None, "invalid asset pointer")
        return obj

    def resolve(self, file, ptr):
        return self.get(file, ptr.m_FileID, ptr.m_PathID)

    def script(self, obj, data):
        require(len(data) >= 32 and one("i", data, 28) == 0,
                "unexpected MonoBehaviour header")
        script = self.get(obj.assets_file, *unpack("iq", data, 16))
        if script is None:
            return ""
        require(script.assets_file.name == "globalgamemanagers.assets" and
                script.type.name == "MonoScript", "unexpected script asset")
        return self.script_names[script.path_id]

    def components(self, game_object):
        require(game_object.type.name == "GameObject", "expected GameObject")
        for entry in game_object.read().m_Component:
            obj = self.resolve(game_object.assets_file, entry.component)
            if obj:
                yield obj

    def named_components(self, game_object):
        for obj in self.components(game_object):
            if obj.type.name == "MonoBehaviour":
                raw = obj.get_raw_data()
                yield self.script(obj, raw), obj, raw

    def read_scene(self):
        names = {"IslandMarket", "PrefabsDirectory", "DebugMarketTracker", "CurrencyMarket"}
        result = {name: [] for name in names}
        for obj in self.level.objects.values():
            if obj.type.name != "MonoBehaviour":
                continue
            raw = obj.get_raw_data()
            name = self.script(obj, raw)
            if name in names:
                result[name].append((obj, raw))
        require({k: len(v) for k, v in result.items()} ==
                {"IslandMarket": 32, "PrefabsDirectory": 1, "DebugMarketTracker": 1, "CurrencyMarket": 1},
                "unexpected market directory or count")
        return result

    def world_transform(self, transform, seen=frozenset()):
        key = (transform.assets_file.name, transform.path_id)
        require(key not in seen and len(seen) < 32, "invalid transform ancestry")
        t = transform.read()
        pos, scl = xyz(t.m_LocalPosition), xyz(t.m_LocalScale)
        rot = (*xyz(t.m_LocalRotation), t.m_LocalRotation.w)
        norm = math.sqrt(sum(x * x for x in rot))
        require(0.999 <= norm <= 1.001 and all(x > 0 for x in scl), "invalid transform")
        rot = tuple(x / norm for x in rot)
        parent = self.resolve(transform.assets_file, t.m_Father)
        if parent is None:
            require(t.m_Father.m_PathID == 0, "missing transform parent")
            return pos, rot, scl
        ppos, prot, pscl = self.world_transform(parent, seen | {key})
        require(max(pscl) - min(pscl) <= 0.0001, "nonuniform ancestor scale")
        return add(ppos, rotate(prot, mul(pscl, pos))), qmul(prot, rot), mul(pscl, scl)

    def decode_goods(self, directory):
        obj, raw = directory
        n = one("i", raw, 32)
        require(n == 390, "unexpected size of prefab directory")
        goods = []
        for g in range(1, 65):
            idx = g + 170 if g > 30 else g
            file_id, path_id = unpack("iq", raw, 36 + 12 * idx)
            if not path_id:
                require(g == 45, f"unexpected empty good slot {g}")
                continue
            game_object = self.get(obj.assets_file, file_id, path_id)
            require(game_object is not None, f"unresolved prefab {idx}")
            comp = list(self.named_components(game_object))
            ship = [(k, o, d) for k, o, d in comp if k in PORTABLE_ITEM_TYPES]
            good = [(k, o, d) for k, o, d in comp if k == "Good"]
            save = [(k, o, d) for k, o, d in comp if k == "SaveablePrefab"]
            require(len(ship) == len(good) == len(save) == 1, f"unrecognized good {g}")
            item_type, item, data = ship[0]
            require(one("i", save[0][2], 32) == idx, f"prefab identity mismatch {g}")
            origin, variation = unpack("if", good[0][2], str_end(good[0][2], 40))
            value_offset = item_value_offset(data)
            item_fields_end = str_end(data, value_offset + 4) + 100
            health, amount = unpack("ff", data, item_fields_end - 16)
            base = one("i", data, value_offset)
            if item_type == "ShipItemCrate":
                content = self.get(item.assets_file, *unpack("iq", data, item_fields_end))
                require(content is not None, f"missing crate contents {g}")
                food = [(o, d) for k, o, d in self.named_components(content) if k == "ShipItemFood"]
                if food:
                    require(len(food) == 1, f"ambiguous crate food {g}")
                    base = 2 * (one("i", food[0][1], item_value_offset(food[0][1])) * amount + 20)
            if g == 51 and base == 0:
                continue  # Zero-value vanilla good is outside the Cargo V1 payable subset.
            require(0 < base < 1_000_000 and 0 < variation < 10 and
                    0 <= health < 10_000 and 0 <= amount < 10_000,
                    f"invalid market fields for good {g}")
            goods.append({"Good": g, "Prefab": idx, "BasePrice": base, "Variation": variation,
                          "MinHealth": health if item_type == "ShipItemBottle" else 0,
                          "MinAmount": amount if item_type in ("ShipItemCrate", "ShipItemSalt") else 0,
                          "Health": health, "Amount": amount, "UniqueOrigin": origin})
        return goods

    def decode_market(self, entry, goods, cap, *, native_spawn=False):
        obj, raw = entry
        gn = one("i", raw, 36)
        require(gn == 65, "unexpected good count")
        prod = unpack("65f", raw, 40)
        lim, _, override, converts, _, duration = unpack("fff?3xff", raw, 40 + gn * 4)
        require(override >= 0 and duration > 0, "invalid market settings")
        go = self.get(obj.assets_file, *unpack("iq", raw, 0))
        scripts = list(self.named_components(go))
        p = [data for name, _, data in scripts if name == "Port"]
        warehouse = [o for name, o, _ in scripts if name == "IslandMarketWarehouseArea"]
        cs = list(self.components(go))
        tr = [x for x in cs if x.type.name == "Transform"]
        col = [x.read() for x in cs if x.type.name == "BoxCollider" and x.read().m_IsTrigger]
        require(len(p) == len(warehouse) == len(tr) == len(col) == 1, "market components ambiguous")
        port_id = one("i", p[0], 32)
        currency = one("i", p[0], str_end(p[0], 44) + 24)
        require(0 <= port_id < 34 and 0 <= currency <= 3, "invalid port")
        pos, q, scale = self.world_transform(tr[0])
        # Keep the Format 1 position and pinned live checkout's admission anchor.
        x, y, z = add(pos, rotate(q, (0.0, 1.0, 0.0)))
        # Exact 27456040 IslandMarket.SpawnGood uses the static Vector3.up.
        spawn = add(pos, (0.0, 1.0, 0.0)) if native_spawn else (x, y, z)
        yaw = math.degrees(math.atan2(2 * (q[3] * q[1] + q[0] * q[2]),
                                     1 - 2 * (q[0] ** 2 + q[1] ** 2)))
        cx, cy, cz = add(pos, rotate(q, mul(scale, xyz(col[0].m_Center))))
        sx, sy, sz = mul(scale, xyz(col[0].m_Size))
        rows = [dict(g, Production=prod[g["Good"]], PurchaseLimit=lim,
                     Buyable=g["UniqueOrigin"] in (-1, port_id)) for g in goods]
        return dict(PortId=port_id, Currency=currency, X=x, Y=y, Z=z, Yaw=yaw,
                    SpawnX=spawn[0], SpawnY=spawn[1], SpawnZ=spawn[2], Qx=q[0], Qy=q[1], Qz=q[2], Qw=q[3],
                    WarehouseX=pos[0], WarehouseY=pos[1], WarehouseZ=pos[2],
                    TriggerX=cx, TriggerY=cy, TriggerZ=cz,
                    TriggerSizeX=sx, TriggerSizeY=sy, TriggerSizeZ=sz,
                    RestockCap=(override or cap) * 0.33, CycleDuration=duration,
                    AllowsConversion=converts, Goods=rows)


def digest(path):
    with open(path, "rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest()


def export(data, audit_build=None):
    require(audit_build is None or audit_build in AUDITS, "unsupported audit build")
    build = audit_build or BUILD
    version, source_hashes = AUDITS[audit_build] if audit_build else ("1.0.2", FILES)
    for name, expected in source_hashes.items():
        asset = data / name
        require(asset.is_file() and digest(asset) == expected, f"unsupported asset: {name}")
    a = Assets(data, source_hashes)
    scene = a.read_scene()
    tracker = scene["DebugMarketTracker"][0][1]
    production = one("f", tracker, 40)
    cap = one("f", tracker, 52)
    negative, positive = unpack("ff", tracker, 72)
    currency_market = scene["CurrencyMarket"][0][1]
    fx = unpack("4f", currency_market, 36)
    if audit_build:
        # Exact audited release layouts: MonoBehaviour header, four prices, two
        # tuning floats, native exchangeFee at byte 60. Do not infer this
        # fee from the starting rates; VanillaExchange uses its own 0.01f.
        require(len(currency_market) == 64 and one("i", currency_market, 32) == 4 and
                currency_market[60:64] == struct.pack("<f", .01), "vanilla exchange fee changed")
    require(cap > 0 and production > 0 and positive > 0 and negative > 0 and
            all(r > 0 for r in fx), "invalid global tuning")
    goods = a.decode_goods(scene["PrefabsDirectory"][0])
    require(len(goods) == 62, "unexpected count of payable goods")
    ports = sorted((a.decode_market(i, goods, cap, native_spawn=audit_build is not None)
                    for i in scene["IslandMarket"]), key=lambda p: p["PortId"])
    require(len({p["PortId"] for p in ports}) == 32, "duplicate port ID")
    settings = [x.read_typetree()["bundleVersion"] for x in a.files["globalgamemanagers"].objects.values() if x.type.name == "PlayerSettings"]
    require(len(settings) == 1 and settings[0] == version, "unexpected game version")
    return dict(Format=AUDIT_FORMAT if audit_build else 1, GameBuild=build, GameVersion=settings[0],
                AssemblySha256=source_hashes["Managed/Assembly-CSharp.dll"], SourceHashes=source_hashes, PriceCap=cap, PositivePriceMult=positive,
                NegativePriceMult=negative, ProductionMult=production, FX=fx, Ports=ports)


def compare_live_warehouse(audit, baseline):
    """Compare only facts the pinned Warehouse102 implementation actually stores."""
    def f32(value):
        return struct.pack("<f", value)

    def number(text):
        return float(text.strip().removesuffix("f"))

    vector = r"new Vector3\(([^)]+)\)"
    tup = r"new Quaternion\(([^)]+)\)"
    port_pattern = (r"^\s*Add\((\d+), (\d+), (true|false), ([\-\d.eE]+)f, " + vector +
                    r",\s+" + tup + r", " + vector + r",\s+" + vector + r", " + vector + r"\);")
    port_matches = list(re.finditer(port_pattern, baseline, re.MULTILINE))
    offers = [tuple(number(v) for v in m.split(",")) for m in
              re.findall(r"^\s*Offer\(([^)]+)\);", baseline, re.MULTILINE)]
    require(len(offers) == len({row[0] for row in offers}) == 62 and all(len(row) == 9 for row in offers),
            "unexpected Warehouse102 compiled good definitions")
    ports = {p["PortId"]: p for p in audit["Ports"]}
    require(len(port_matches) == len(ports) == 32 and {int(m[1]) for m in port_matches} == set(ports),
            "Warehouse102 port keys differ")
    changed = []

    def compare(key, old, new):
        same = f32(old) == f32(new) if isinstance(old, float) else old == new
        if not same:
            changed.append(f"{key}: {old} -> {new}")

    for src, dst in (("PriceCap", "PriceCap"), ("Positive", "PositivePriceMult"), ("Negative", "NegativePriceMult")):
        values = re.findall(r"\b" + src + r" = ([\d.eE\-]+)f", baseline)
        require(len(values) == 1, f"unexpected Warehouse102 global {src}")
        compare(dst, number(values[0]), audit[dst])
    for m in port_matches:
        port = ports[int(m[1])]
        key = f"port {m[1]}"
        compare(f"{key} currency", int(m[2]), port["Currency"])
        compare(f"{key} converts", m[3] == "true", port["AllowsConversion"])
        # The first literal is the historical merchant anchor, not SpawnGood.
        for prefix, axes, expr in zip(("", "Q", "Warehouse", "Trigger", "TriggerSize"),
                                      ("XYZ", "xyzw", "XYZ", "XYZ", "XYZ"), m.groups()[4:]):
            values = [number(v) for v in expr.split(",")]
            require(len(axes) == len(values), f"unexpected {key} {prefix} shape")
            for axis, old in zip(axes, values):
                field = prefix + axis
                compare(f"{key} {field}", old, port[field])
        goods = {g["Good"]: g for g in port["Goods"]}
        require(len(port["Goods"]) == len(goods) == len(offers) and set(goods) == {row[0] for row in offers},
                f"{key} payable good keys differ")
        for good, *expected in offers:
            current = goods[good]
            row = f"{key} good {int(good)}"
            for field, value in zip(("Prefab", "BasePrice", "Variation", "UniqueOrigin", "Amount", "Health",
                                     "MinAmount", "MinHealth"), expected):
                compare(f"{row} {field}", int(value) if field in ("Prefab", "UniqueOrigin") else value, current[field])
            compare(f"{row} buyable", expected[3] < 0 or int(m[1]) == expected[3], current["Buyable"])
            compare(f"{row} purchase limit", number(m[4]), current["PurchaseLimit"])
    require(not changed, f"{len(changed)} Warehouse102 fact changes:\n" + "\n".join(changed[:30]))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game-dir", required=True, type=Path, help="directory containing Sailwind_Data")
    parser.add_argument("--output", required=True, type=Path,
                        help="new catalog JSON (refuses to overwrite)")
    parser.add_argument("--audit-build", choices=sorted(AUDITS),
                        help="read the exact newer assets for comparison; produces a non-deployable JSON")
    parser.add_argument("--compare-warehouse", type=Path,
                        help="also compare against the repository's vanilla Warehouse102 constants (audit only)")
    args = parser.parse_args()
    if args.compare_warehouse and not args.audit_build:
        parser.error("--compare-warehouse requires --audit-build")
    try:
        gdir = args.game_dir.resolve(strict=True)
        output = args.output.resolve()
        require(not output.is_relative_to(gdir), "output must be outside the game installation")
        require(not output.exists() and output.parent.is_dir(), "output must be a new file in an existing directory")
        data = export(gdir / "Sailwind_Data", args.audit_build)
        if args.compare_warehouse:
            compare_live_warehouse(data, args.compare_warehouse.read_text(encoding="utf-8-sig"))
            print("Warehouse102 pinned facts match at game float precision. "
                  "Audit spawn positions use native world +Y; live prices and stock not certified.")
        text = json.dumps(data, ensure_ascii=True, allow_nan=False, sort_keys=True, separators=(",", ":")) + "\n"
        with output.open("x", encoding="utf-8", newline="\n") as f:
            f.write(text)
        print(f"{'Audit only: wrote' if args.audit_build else 'Wrote'} {len(data['Ports'])} ports, {len(data['Ports'][0]['Goods'])} goods per port")
    except (ValueError, OSError, ImportError, struct.error) as error:
        print(f"Catalog export failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
