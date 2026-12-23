#!/usr/bin/env python3
"""Regenerate compact semantic prefab evidence from local, licensed game files; no Unity launch."""
import argparse
import hashlib
from pathlib import Path
import runpy
import struct
from collections import defaultdict

HERE = Path(__file__).resolve().parent
game = runpy.run_path(str(HERE / 'export-vanilla-cargo-catalog.py'))
bottles = {10, 11, 12, 13, 40, 55, 56, 57, 58, 59, 70, 100, 101, 102, 103, 206, 228}
food = {31,32,33,34,35,36,37,38,39,41,42,43,44,45,46,48,49,50,51,52,53,54,140,141,142,143,144,145,146,147,148,149,150,151,152,153,154,155,*range(342,370)}
domains = {'Caulk': {166}, 'Meals': bottles | food | {96,97,98,156,157}, 'Water': bottles | {156,157,382,383,384}, 'Charts': set(range(115,120))}

# 27613042 renumbered MonoScripts, leaving all 33 canonical evidence rows unchanged.
METADATA_106 = "22f4276b9a7c8442426c8cc77bf60756c129aab4bd0f34b504c4fbf4f3816462"

def canonical_script(i, shifted):
    if not shifted or i < 308:
        return i
    if i == 308:
        raise ValueError("Unexpected script outside the surveyed layout")
    return i - 1

def canonical_bytes(o, payload, shifted):
    if not shifted or o.serialized_type.class_id != 114:
        return payload
    script, = struct.unpack_from('<q', payload, 20)
    return payload[:20] + struct.pack('<q', canonical_script(script, shifted)) + payload[28:]

def descriptor(result, o, path_id):
    t = o.serialized_type
    result.update(struct.pack('<qi',path_id,t.class_id))
    if t.class_id == 114:
        result.update(t.script_id)
    result.update(t.old_type_hash)

def survey(data):
    import UnityPy
    a = game['Assets'](data, ['level24','globalgamemanagers.assets'])
    shifted = game['digest'](data / 'globalgamemanagers.assets') == METADATA_106
    directory, raw = a.read_scene()['PrefabsDirectory'][0]
    table, = struct.unpack_from('<i',raw,32)
    assert 385 <= table <= 4096
    rows = []
    for domain, slots in sorted(domains.items()):
        objects = defaultdict(set)
        dependency_counts = defaultdict(int)
        def external(file,i):
            assert 0 <= i <= len(file.externals)
            dependency_counts[file.name] = max(dependency_counts[file.name], i)
            return Path(file.externals[i-1].path).name if i else file.name
        def add(o):
            objects[o.assets_file.name].add(o.path_id)
        def add_script(o, payload):
            i, j = struct.unpack_from('<iq',payload,16)
            assert external(o.assets_file,i) == 'globalgamemanagers.assets'
            add(a.get(o.assets_file,i,j))
        add_script(directory, raw)
        sig=hashlib.sha256()
        descriptor(sig,directory,directory.path_id)
        sig.update(canonical_bytes(directory, raw[:32], shifted))
        for slot in sorted(slots):
            i,j=struct.unpack_from('<iq',raw,36+12*slot)
            sig.update(struct.pack('<iiq',slot,i,j))
            name=external(a.level,i)
            if name not in a.files:
                a.files[name]=UnityPy.load(str(data/name)).file
            go=a.get(a.level,i,j)
            assert go.type.name=='GameObject'
            add(go)
            for entry in go.read().m_Component:
                external(go.assets_file,entry.component.m_FileID)
            for script, o, payload in a.named_components(go):
                assert script
                add(o)
                add_script(o,payload)
        def row(kind,name,indices,digest):
            refs = a.files[name].externals[:dependency_counts[name]]
            names = ';'.join(r.path for r in refs)
            assert not any(x in names for x in ('|','\n'))
            rows.append('|'.join((domain,kind,name,names,','.join(str(v) for v in indices),digest)))
        row('directory',a.level.name,[directory.path_id,*sorted(slots)],sig.hexdigest())
        for name,ids in sorted(objects.items()):
            h=hashlib.sha256()
            canonical = []
            for id in sorted(ids):
                o=a.files[name].objects[id]
                canonical.append(canonical_script(id, shifted) if name == 'globalgamemanagers.assets' else id)
                descriptor(h,o,canonical[-1])
                b=canonical_bytes(o,o.get_raw_data(),shifted)
                h.update(struct.pack('<i',len(b))); h.update(b)
            row('objects',name,canonical,h.hexdigest())
    return '\n'.join(rows)+'\n'

if __name__ == '__main__':
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument('--data',required=True,type=Path)
    cli.add_argument('--write',action='store_true',help='write the new survey instead of verifying it')
    args=cli.parse_args()
    evidence=HERE.parent/'Runtime'/'NativeGameplayAssets.v1.txt'
    actual=survey(args.data)
    if args.write:
        evidence.write_bytes(actual.encode('ascii'))
    elif evidence.read_text(encoding='ascii') != actual:
        raise SystemExit('Native prefab domain evidence differs. Inspect the difference before changing the contract.')
    print('Caulking, meals, water and charts:',len(actual.splitlines()),'domain/file records,',hashlib.sha256(actual.encode('ascii')).hexdigest())
