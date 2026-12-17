#!/usr/bin/env python3
"""Verify numeric RecoveryPort positions from a pinned, locally installed Sailwind (including Steam build 27456040).

This does not start the game or copy Unity assets; output is numeric scene facts only.
It surveys enabled static objects, not runtime registration, ship berth obstruction or mod policy.
"""
import argparse
import hashlib
import math
from pathlib import Path
import runpy
import sys

shared = runpy.run_path(str(Path(__file__).with_name("export-vanilla-cargo-catalog.py")))
Assets, unpack, one, require = (shared[n] for n in ("Assets", "unpack", "one", "require"))

HOT_BUILD = "27456040"
HOT_FILES = {
    "Managed/Assembly-CSharp.dll": "812a5ce320d8acec4e000467c263b8cc1c72d66895dd82a4180290ec8ba1883d",
    "globalgamemanagers": "ff186a01c3778da98ca4d714d2d9a121791aa596b2952521e019849629530717",
    "globalgamemanagers.assets": "6e3db89d5266eee7ee6808ad2a9995df5706abfd762cb1294cfdabff85e4e6df",
    "level24": "14b86e89a53e431dba255e63be6a9650f9f32f70e788678fd9f74cbfee39d0ad",
}

EXPECTED_PORT_IDS = (0, 1, 2, 3, 4, 5, 6, 9, 10, 11, 12, 13, 14, 15, 16, 17,
                     18, 19, 20, 21, 22, 23, 25, 26, 27, 28, 29, 30, 31, 32)


def active_ancestry(a, transform):
    # RecoveryPort.Start reparents to the shifting world with worldPositionStays.
    # Require the verified source chain, not inactive scene templates.
    ancestor_names = []
    visited = set()
    while transform is not None:
        key = (transform.assets_file.name, transform.path_id)
        require(key not in visited and len(visited) < 32, "invalid transform ancestry")
        visited.add(key)
        t = transform.read()
        go = a.resolve(transform.assets_file, t.m_GameObject).read()
        if not go.m_IsActive:
            return False
        ancestor_names.append(go.m_Name)
        transform = a.resolve(transform.assets_file, t.m_Father)
    require(ancestor_names[-1] == "_shifting world", "unexpected root frame")
    return True


def extract(path, build=shared["BUILD"]):
    files = HOT_FILES if build == HOT_BUILD else shared["FILES"]
    for name in ("Managed/Assembly-CSharp.dll", "globalgamemanagers", "globalgamemanagers.assets", "level24"):
        require(shared["digest"](path / name) == files[name], "unsupported build: " + name)
    a = Assets(path)
    recovery, = [k for k, v in a.script_names.items() if v == "RecoveryPort"]
    port_script, = [k for k, v in a.script_names.items() if v == "Port"]
    level = a.level
    files = {i + 1 for i, e in enumerate(level.externals)
             if Path(e.path).name == "globalgamemanagers.assets"}
    rows = {}
    for obj in level.objects.values():
        if obj.type.name != "MonoBehaviour":
            continue
        raw = obj.get_raw_data()
        file_id, script_id = unpack("iq", raw, 16)
        if file_id not in files or script_id != recovery:
            continue
        require(len(raw) == 84 and one("I", raw, 12) in (0, 1), "unexpected RecoveryPort layout")
        if not one("I", raw, 12):
            continue
        go = a.get(level, *unpack("iq", raw, 0))
        transform, = [x for x in a.components(go) if x.type.name == "Transform"]
        if not active_ancestry(a, transform):
            continue
        parent = a.get(level, *unpack("iq", raw, 68))
        require(parent is not None and parent.type.name == "MonoBehaviour", "missing live RecoveryPort.parentPort")
        raw_parent = parent.get_raw_data()
        file_id, script_id = unpack("iq", raw_parent, 16)
        require(file_id in files and script_id == port_script, "RecoveryPort parent is not Port")
        port_id = one("i", raw_parent, 32)
        require(port_id not in rows, "ambiguous native recovery parent port")
        pos, rot, _ = a.world_transform(transform)
        require(all(math.isfinite(x) for x in (*pos, *rot)), "non-finite recovery placement")
        rows[port_id] = (obj.path_id, *pos, *rot)
    require(tuple(sorted(rows)) == EXPECTED_PORT_IDS, "unexpected enabled RecoveryPort set")
    header = "portId,recoveryNodeId,x,y,z,qx,qy,qz,qw\n"
    return (header + "".join("%d,%d,%.6f,%.6f,%.6f,%.6f,%.6f,%.6f,%.6f\n" % (port_id, *rows[port_id])
                             for port_id in sorted(rows))).encode("ascii")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("data", type=Path)
    cli.add_argument("--verify", type=Path)
    cli.add_argument("--steam-build", choices=(shared["BUILD"], HOT_BUILD), default=shared["BUILD"])
    args = cli.parse_args()
    result = extract(args.data, args.steam_build)
    if args.verify is None:
        sys.stdout.buffer.write(result)
    else:
        require(args.verify.read_bytes().replace(b"\r\n", b"\n") == result, "RecoveryPort fixture drift")
        print("Verified 30 enabled RecoveryPort bindings; SHA256 " + hashlib.sha256(result).hexdigest())
