"""Доказательства для Mod/ModRatings.tsv: какие моды задействовались в прогонах без расхождений (журналы прогонов в
LocalLow\...\RWMLWC\<прогон>). Печатает JSON: packageId -> что проверено. Уровни и примечания в ModRatings.tsv
сведены вручную из этого вывода, журнала B и docs/research/mods-*.md.

    python -I tools/mod_ratings_evidence.py
"""
import os, re, sys, glob, json
from xml.etree import ElementTree as ET
WS = r'D:\SteamLibrary\steamapps\workshop\content\294100'
RES = os.path.join(os.environ['USERPROFILE'], 'AppData', 'LocalLow', 'Ludeon Studios', 'RimWorld by Ludeon Studios', 'RWMLWC')
REPO = r'E:\claude\RWMLWC'
def active(path):
    t = open(path, encoding='utf-8').read().split('<knownExpansions>')[0]
    return [x.strip().lower() for x in re.findall(r'<li>([^<]+)</li>', t)]
lists = {'p1': active(REPO + r'\docs\research\mods-3836442447-ModsConfig-all-compat.xml'), 'p2': active(REPO + r'\docs\research\mods-3844633822-ModsConfig.xml'), 'p3': active(REPO + r'\docs\research\mods-miki-20261130-ModsConfig.xml')}
mods = {}
for d in os.listdir(WS):
    ab = os.path.join(WS, d, 'About', 'About.xml')
    if not os.path.exists(ab): continue
    try:
        raw = open(ab, encoding='utf-8-sig', errors='ignore').read()
        pid = re.search(r'<packageId>\s*([^<]+?)\s*</packageId>', raw, re.I)
        nm = re.search(r'<name>\s*([^<]+?)\s*</name>', raw, re.I)
        if pid: mods[pid.group(1).lower()] = {'name': nm.group(1) if nm else d, 'dir': os.path.join(WS, d)}
    except Exception: pass
byname = {v['name'].lower(): k for k, v in mods.items()}
# defName -> packageId (only mods from the lists)
want = set(lists['p1']) | set(lists['p2']) | set(lists['p3'])
def2mod = {}
for pid in want:
    m = mods.get(pid)
    if not m: continue
    for root, dirs, files in os.walk(m['dir']):
        if 'Defs' not in root: continue
        for f in files:
            if not f.endswith('.xml'): continue
            try:
                for dn in re.findall(r'<defName>\s*([^<\s]+)\s*</defName>', open(os.path.join(root, f), encoding='utf-8', errors='ignore').read()):
                    def2mod.setdefault(dn, pid)
            except Exception: pass
ev = {}
def add(pid, what):
    if pid: ev.setdefault(pid, set()).add(what)
runs = {'modmech': ['t098b', 't087p1', 'cache1', 'cache2', 't103a', 't105a'], 'modweapons': ['t103b', 't105b'], 'modevents': ['t103c', 't105c'], 'modwinclicks': ['t100c', 't103d', 't105d'], 'modsites': ['t099b', 't099c', 't101k', 't101n'], 'gravship': ['t102a']}
for kind, names in runs.items():
    for r in names:
        p = os.path.join(RES, r, 'c1', 'automation-log.txt')
        if not os.path.exists(p): continue
        for line in open(p, encoding='utf-8', errors='replace'):
            for m in re.finditer(r'modmech: press \[(.+?)\] (\S+)', line):
                add(byname.get(m.group(1).lower()) or def2mod.get(m.group(2)), 'кнопки построек')
            m = re.search(r'modweapons: round \d+ at tick \d+: (.+)$', line)
            if m:
                for dn in m.group(1).split(','): add(def2mod.get(dn.strip()), 'оружие и бой')
            m = re.search(r'modevents: round \d+ at tick \d+: (.+)$', line)
            if m:
                for part in m.group(1).split(','):
                    part = part.strip()
                    if part.startswith('quest '): add(def2mod.get(part[6:].split(':')[0]), 'задания')
                    else:
                        dn, _, res = part.partition(':')
                        if res == 'fired': add(def2mod.get(dn), 'события')
            m = re.search(r'modsites: made faction (\S+) ', line)
            if m: add(def2mod.get(m.group(1)), 'поселение фракции (карта)')
sys.stdout.reconfigure(encoding='utf-8')
print(json.dumps({'counts': {k: len(v) for k, v in lists.items()}, 'evidence': {k: sorted(v) for k, v in ev.items()}, 'names': {k: mods[k]['name'] for k in ev if k in mods}}, ensure_ascii=False))
