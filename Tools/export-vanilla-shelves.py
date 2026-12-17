"""Generate the vanilla 1.0.2 physical shelf index (numeric scene facts only).

Run beside export-vanilla-cargo-catalog.py with UnityPy 1.25.4 and a local
Sailwind_Data path. No item prices, player state or Unity assets are exported.
"""
from pathlib import Path
import argparse
import hashlib
import runpy

import UnityPy

shared = runpy.run_path(str(Path(__file__).with_name("export-vanilla-cargo-catalog.py")))
Assets, unpack, one, require = (shared[n] for n in ("Assets", "unpack", "one", "require"))


def extract(path):
    for name in ("Managed/Assembly-CSharp.dll", "globalgamemanagers.assets", "level24"):
        require(shared["digest"](path / name) == shared["FILES"][name], "unsupported build")
    a = Assets(path)
    script, = [k for k, v in a.script_names.items() if v == "ShopItemSpawner"]
    rows = []
    for file in sorted(path.glob("level*")):
        if not file.name[5:].isnumeric():
            continue
        level = UnityPy.load(str(file)).file
        scripts = {i + 1 for i, e in enumerate(level.externals)
                   if Path(e.path).name == "globalgamemanagers.assets"}
        for obj in level.objects.values():
            if obj.type.name != "MonoBehaviour":
                continue
            raw = obj.get_raw_data()
            i, j = unpack("iq", raw, 16)
            if i not in scripts or j != script:
                continue
            require(len(raw) == 64, "unexpected spawner layout")
            go = a.get(level, *unpack("iq", raw, 0))
            tr, = [x for x in a.components(go) if x.type.name == "Transform"]
            pos, _, _ = a.world_transform(tr)
            i, j = unpack("iq", raw, 32)
            require(0 < i <= len(level.externals), "missing prefab")
            name = Path(level.externals[i - 1].path).name
            if name not in a.files:
                a.files[name] = UnityPy.load(str(path / name)).file
            item = a.get(level, i, j)
            prefab, = [one("i", r, 32) for n, _, r in a.named_components(item) if n == "SaveablePrefab"]
            require(1 <= prefab < 390, "unexpected vanilla prefab")
            rows.append((int(file.name[5:]), obj.path_id, prefab, *pos))
    require(len(rows) == 2660, "unexpected native slot count")
    result = "".join("%d,%d,%d,%.4f,%.4f,%.4f\n" % r for r in sorted(rows)).encode("ascii")
    require(hashlib.sha256(result).hexdigest() == "b639a8d92a3c42611c05f314f007013ba2eb6ef90cf54099bef8506eeb18aefd", "unverified slot layout")
    return result


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("data", type=Path)
    args = cli.parse_args()
    out = Path(__file__).resolve().parents[1] / "WorldServer" / "Data" / "vanilla-shelves.csv"
    out.write_bytes(extract(args.data))
