#!/usr/bin/env python3
"""T-087: сравнить кольцевые буферы Rand двух клиентов (randring.txt из отчётов об ошибке).

    python tools/compare_randring.py A.zip|A.txt B.zip|B.txt [--context 6]

По каждой карте (и глобальному контексту, карта -1) вызовы Rand сравниваются по порядку, начиная с общего тика
(буферы двух клиентов выгружены с разных тиков). Первое несовпадение — тик, этап, тикающая вещь (номер, def,
подпись из легенды) или счётчик Rand (значит, между записями были вызовы мимо записи). Рядом — соседние записи.
"""
import sys, zipfile, io, argparse

PHASES = {0: 'прочее', 1: 'MapPreTick', 2: 'MapPostTick', 3: 'WorldTick'}


def read(path):
    if path.lower().endswith('.zip'):
        with zipfile.ZipFile(path) as z:
            return z.read('randring.txt').decode('utf-8')
    with open(path, encoding='utf-8') as f:
        return f.read()


def parse(text):
    rows, legend = [], {}
    for line in text.splitlines():
        if line.startswith('# ') and ';' in line and (line[2:3].isdigit() or (line[2:3] == '-' and line[3:4].isdigit())):
            parts = line[2:].split(';', 2)
            legend[int(parts[0])] = (parts[1], parts[2] if len(parts) > 2 else '')
            continue
        if not line or line.startswith('#'):
            continue
        t, m, ph, th, it = line.split(';')
        rows.append((int(t), int(m), int(ph), int(th), int(it)))
    return rows, legend


def by_map(rows, start):
    out = {}
    for r in rows:
        if r[0] >= start:
            out.setdefault(r[1], []).append(r)
    return out


def fmt(r, legend):
    t, m, ph, th, it = r
    name = ''
    if th != -1:
        d = legend.get(th)
        name = f' {d[0]} «{d[1]}»' if d else ' ?'
    return f'тик {t} {PHASES.get(ph, ph)} вещь {th}{name} счётчик {it}'


def main():
    try:
        sys.stdout.reconfigure(encoding='utf-8')
    except Exception:
        pass
    ap = argparse.ArgumentParser()
    ap.add_argument('a'); ap.add_argument('b'); ap.add_argument('--context', type=int, default=6)
    args = ap.parse_args()
    ra, la = parse(read(args.a)); rb, lb = parse(read(args.b))
    if not ra or not rb:
        print('пустой буфер в одном из файлов'); return 1
    start = max(ra[0][0], rb[0][0])
    end = min(ra[-1][0], rb[-1][0])
    print(f'A: {len(ra)} записей, тики {ra[0][0]}–{ra[-1][0]}; B: {len(rb)}, тики {rb[0][0]}–{rb[-1][0]}; сравниваю с тика {start} по {end}')
    ma, mb = by_map(ra, start), by_map(rb, start)
    first = None
    for m in sorted(set(ma) | set(mb)):
        xa = [r for r in ma.get(m, []) if r[0] <= end]
        xb = [r for r in mb.get(m, []) if r[0] <= end]
        n = min(len(xa), len(xb))
        idx = next((i for i in range(n) if xa[i][0] != xb[i][0] or xa[i][2:] != xb[i][2:]), None)
        if idx is None and len(xa) != len(xb):
            idx = n
        label = 'глобальный' if m == -1 else f'карта {m}'
        if idx is None:
            print(f'{label}: совпадает ({n} вызовов)')
            continue
        tick = (xa[idx] if idx < len(xa) else xb[idx])[0]
        print(f'{label}: РАЗНИЦА на вызове {idx} (тик {tick})')
        if first is None or tick < first[0]:
            first = (tick, label, xa, xb, idx)
    if first is None:
        print('Расхождения в записанных вызовах нет.')
        return 0
    tick, label, xa, xb, idx = first
    print(f'\nПервое по времени: {label}, тик {tick}, вызов {idx}')
    lo, hi = max(0, idx - args.context), idx + args.context
    for side, xs, lg in (('A', xa, la), ('B', xb, lb)):
        print(f'--- {side}')
        for i in range(lo, min(hi, len(xs))):
            print(('>> ' if i == idx else '   ') + fmt(xs[i], lg))
    return 0


if __name__ == '__main__':
    sys.exit(main())
