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

# Canonical v1 MonoScript IDs resolved by (Assembly, Namespace, ClassName) across all 1.0.x builds.
CANONICAL_SCRIPTS = {
    ('Assembly-CSharp.dll', '', 'ShipItemOakum'): 173,
    ('Assembly-CSharp.dll', '', 'ShipItemBottle'): 249,
    ('Assembly-CSharp.dll', '', 'CookableFoodSoup'): 308,
    ('Assembly-CSharp.dll', '', 'Mug'): 382,
    ('Assembly-CSharp.dll', '', 'SoupSpill'): 514,
    ('Assembly-CSharp.dll', '', 'ShipItemElixir'): 520,
    ('Assembly-CSharp.dll', '', 'PrefabsDirectory'): 728,
    ('Assembly-CSharp.dll', '', 'ShipItemFood'): 848,
    ('Assembly-CSharp.dll', '', 'ShipItemSoup'): 911,
    ('Assembly-CSharp.dll', '', 'SaveablePrefab'): 912,
    ('Assembly-CSharp.dll', '', 'CookableFoodKettle'): 950,
    ('Assembly-CSharp.dll', '', 'ShipItemRandomElixir'): 990,
    ('Assembly-CSharp.dll', '', 'FoodState'): 1060,
    ('Assembly-CSharp.dll', '', 'Good'): 1150,
    ('Assembly-CSharp.dll', '', 'ShipItemKettle'): 1166,
    ('Assembly-CSharp.dll', '', 'CookableFood'): 1185,
    ('Assembly-CSharp.dll', '', 'BottleDrinking'): 1266,
    ('Assembly-CSharp.dll', '', 'ShipItemFoldable'): 1338,
}

def build_script_map(ggm_file):
    by_key = {}
    ambiguous = set()
    for pid, obj in ggm_file.objects.items():
        if obj.serialized_type.class_id != 115:
            continue
        d = obj.read()
        key = (d.m_AssemblyName, d.m_Namespace, d.m_ClassName)
        if key in ambiguous:
            continue
        if key in by_key:
            del by_key[key]
            ambiguous.add(key)
        else:
            by_key[key] = pid
    actual_to_canonical = {}
    for key, canon_id in CANONICAL_SCRIPTS.items():
        if key in ambiguous or key not in by_key:
            raise ValueError(f"Missing or ambiguous canonical MonoScript: {key}")
        actual_to_canonical[by_key[key]] = canon_id
    return actual_to_canonical

def canonical_script(i, actual_to_canonical):
    if i not in actual_to_canonical:
        raise ValueError(f"Unexpected script PathID {i} outside the surveyed layout")
    return actual_to_canonical[i]

def canonical_bytes(o, payload, actual_to_canonical):
    if o.serialized_type.class_id != 114:
        return payload
    script, = struct.unpack_from('<q', payload, 20)
    return payload[:20] + struct.pack('<q', canonical_script(script, actual_to_canonical)) + payload[28:]

def descriptor(result, o, path_id):
    t = o.serialized_type
    result.update(struct.pack('<qi',path_id,t.class_id))
    if t.class_id == 114:
        result.update(t.script_id)
    result.update(t.old_type_hash)

def survey(data):
    import UnityPy
    a = game['Assets'](data, ['level24','globalgamemanagers.assets'])
    actual_to_canonical = build_script_map(a.files['globalgamemanagers.assets'])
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
        sig.update(canonical_bytes(directory, raw[:32], actual_to_canonical))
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
            entries = sorted(
                ((canonical_script(id, actual_to_canonical) if name == 'globalgamemanagers.assets' else id), id)
                for id in ids
            )
            canonical = []
            for canon_id, actual_id in entries:
                o=a.files[name].objects[actual_id]
                canonical.append(canon_id)
                descriptor(h,o,canon_id)
                b=canonical_bytes(o,o.get_raw_data(),actual_to_canonical)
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
