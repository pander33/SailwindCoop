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
    def __init__(self, path):
        import UnityPy
        require(UnityPy.__version__ == "1.25.4", "use UnityPy==1.25.4")
        # Only the required metadata and prefab files; UnityPy does not run game code.
        self.env = UnityPy.load(*(str(path / k) for k in FILES if "/" not in k))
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

    def decode_market(self, entry, goods, cap):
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
        x, y, z = add(pos, rotate(q, (0.0, 1.0, 0.0)))
        yaw = math.degrees(math.atan2(2 * (q[3] * q[1] + q[0] * q[2]),
                                     1 - 2 * (q[0] ** 2 + q[1] ** 2)))
        cx, cy, cz = add(pos, rotate(q, mul(scale, xyz(col[0].m_Center))))
        sx, sy, sz = mul(scale, xyz(col[0].m_Size))
        rows = [dict(g, Production=prod[g["Good"]], PurchaseLimit=lim,
                     Buyable=g["UniqueOrigin"] in (-1, port_id)) for g in goods]
        return dict(PortId=port_id, Currency=currency, X=x, Y=y, Z=z, Yaw=yaw,
                    SpawnX=x, SpawnY=y, SpawnZ=z, Qx=q[0], Qy=q[1], Qz=q[2], Qw=q[3], WarehouseX=pos[0], WarehouseY=pos[1], WarehouseZ=pos[2],
                    TriggerX=cx, TriggerY=cy, TriggerZ=cz,
                    TriggerSizeX=sx, TriggerSizeY=sy, TriggerSizeZ=sz,
                    RestockCap=(override or cap) * 0.33, CycleDuration=duration,
                    AllowsConversion=converts, Goods=rows)


def digest(path):
    with open(path, "rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest()


def export(data):
    for name, expected in FILES.items():
        asset = data / name
        require(asset.is_file() and digest(asset) == expected, f"unsupported asset: {name}")
    a = Assets(data)
    scene = a.read_scene()
    tracker = scene["DebugMarketTracker"][0][1]
    production = one("f", tracker, 40)
    cap = one("f", tracker, 52)
    negative, positive = unpack("ff", tracker, 72)
    fx = unpack("4f", scene["CurrencyMarket"][0][1], 36)
    require(cap > 0 and production > 0 and positive > 0 and negative > 0 and
            all(r > 0 for r in fx), "invalid global tuning")
    goods = a.decode_goods(scene["PrefabsDirectory"][0])
    require(len(goods) == 62, "unexpected count of payable goods")
    ports = sorted((a.decode_market(i, goods, cap) for i in scene["IslandMarket"]), key=lambda p: p["PortId"])
    require(len({p["PortId"] for p in ports}) == 32, "duplicate port ID")
    settings = [x.read_typetree()["bundleVersion"] for x in a.files["globalgamemanagers"].objects.values() if x.type.name == "PlayerSettings"]
    require(len(settings) == 1 and settings[0] == "1.0.2", "unexpected game version")
    return dict(Format=1, GameBuild=BUILD, GameVersion=settings[0], AssemblySha256=FILES["Managed/Assembly-CSharp.dll"],
                SourceHashes=FILES, PriceCap=cap, PositivePriceMult=positive,
                NegativePriceMult=negative, ProductionMult=production, FX=fx, Ports=ports)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game-dir", required=True, type=Path, help="directory containing Sailwind_Data")
    parser.add_argument("--output", required=True, type=Path,
                        help="new catalog JSON (refuses to overwrite)")
    args = parser.parse_args()
    try:
        gdir = args.game_dir.resolve(strict=True)
        output = args.output.resolve()
        require(not output.is_relative_to(gdir), "output must be outside the game installation")
        require(not output.exists() and output.parent.is_dir(), "output must be a new file in an existing directory")
        data = export(gdir / "Sailwind_Data")
        text = json.dumps(data, ensure_ascii=True, allow_nan=False, sort_keys=True, separators=(",", ":")) + "\n"
        with output.open("x", encoding="utf-8", newline="\n") as f:
            f.write(text)
        print(f"Wrote {len(data['Ports'])} ports, {len(data['Ports'][0]['Goods'])} goods per port")
    except (ValueError, OSError, ImportError, struct.error) as error:
        print(f"Catalog export failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
