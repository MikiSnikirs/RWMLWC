"""Сравнить два отчёта об ошибке (zip из bugreports/) одного расхождения.

Запуск: python -I tools/compare_bugreports.py <отчёт A.zip> <отчёт B.zip>

- state.txt: какие части хеша мира и карт различаются;
- things-mapN.txt (есть в автоотчётах о расхождении): первые различающиеся строки списков вещей;
- things-at-<тик>-mapN.txt (v14): какие вещи разошлись на тике проверки;
- saveload-check.txt (v14): что поменяли сохранение и загрузка у отдающего мир;
- report.txt обоих — тик, игроки, карты.
"""
import sys
import zipfile


def parts(line):
    return dict(p.split("=", 1) for p in line.split(";") if "=" in p)


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    za, zb = zipfile.ZipFile(sys.argv[1]), zipfile.ZipFile(sys.argv[2])
    for name, z in (("A", za), ("B", zb)):
        print(f"--- {name}: {z.filename}")
        print("\n".join(z.read("report.txt").decode("utf-8").splitlines()[:12]))
    sa = za.read("state.txt").decode("utf-8").splitlines()
    sb = zb.read("state.txt").decode("utf-8").splitlines()
    print("--- state.txt")
    keyed_a = {l.split(";")[0].split("=")[0]: l for l in sa if l}
    keyed_b = {l.split(";")[0].split("=")[0]: l for l in sb if l}
    for key in sorted(set(keyed_a) | set(keyed_b)):
        a, b = keyed_a.get(key), keyed_b.get(key)
        if a == b:
            continue
        if a is None or b is None:
            print(f"{key}: только в {'B' if a is None else 'A'}")
            continue
        pa, pb = parts(a), parts(b)
        diff = [k for k in sorted(set(pa) | set(pb)) if pa.get(k) != pb.get(k)]
        print(f"{key}: различаются {', '.join(diff)}")
    names = sorted(n for n in set(za.namelist()) & set(zb.namelist()) if n.startswith("things-map"))
    for n in names:
        la = za.read(n).decode("utf-8").splitlines()
        lb = zb.read(n).decode("utf-8").splitlines()
        sa_set, sb_set = set(la), set(lb)
        only_a = [l for l in la if l not in sb_set]
        only_b = [l for l in lb if l not in sa_set]
        if only_a or only_b:
            print(f"--- {n}: строк только в A {len(only_a)}, только в B {len(only_b)}")
            for l in only_a[:5]:
                print("  A:", l[:200])
            for l in only_b[:5]:
                print("  B:", l[:200])
    # things-at-<тик>-mapN.txt (v14): хеш каждой вещи на тике, где сервер увидел расхождение (одинаковый у обоих).
    for n in sorted(n for n in set(za.namelist()) & set(zb.namelist()) if n.startswith("things-at-")):
        def table(z):
            out = {}
            for l in z.read(n).decode("utf-8").splitlines():
                cells = l.split(";")
                if len(cells) == 3:
                    out[cells[0]] = (cells[1], cells[2])
            return out
        ta, tb = table(za), table(zb)
        only_a = [k for k in ta if k not in tb]
        only_b = [k for k in tb if k not in ta]
        changed = [k for k in ta if k in tb and ta[k][1] != tb[k][1]]
        if not (only_a or only_b or changed):
            print(f"--- {n}: вещи совпадают ({len(ta)})")
            continue
        print(f"--- {n}: только в A {len(only_a)}, только в B {len(only_b)}, свойства различаются {len(changed)}")
        for k in only_a[:10]:
            print(f"  только A: {k} {ta[k][0]}")
        for k in only_b[:10]:
            print(f"  только B: {k} {tb[k][0]}")
        for k in changed[:20]:
            print(f"  различается: {k} {ta[k][0]}")
    # pawns-mapN.txt: по каждой пешке — какие поля различаются (задание, ранения, здоровье, еда, сон, настроение, мысли).
    # pawns-at-<тик>-mapN.txt — на тике, где сервер увидел расхождение (одинаковый у обоих); pawns-mapN.txt — на тике отчёта.
    for n in sorted(n for n in set(za.namelist()) & set(zb.namelist()) if n.startswith("pawns-")):
        def rows(z):
            out = {}
            for l in z.read(n).decode("utf-8").splitlines():
                cells = l.split(";")
                if len(cells) > 3:
                    out[cells[0]] = (cells[1], parts(l), cells[2])
            return out
        ra, rb = rows(za), rows(zb)
        shown = 0
        for pid in sorted(set(ra) | set(rb), key=lambda x: int(x) if x.isdigit() else 0):
            a, b = ra.get(pid), rb.get(pid)
            if a is None or b is None:
                print(f"--- {n}: пешка {pid} только в {'B' if a is None else 'A'}")
                continue
            fields = [k for k in sorted(set(a[1]) | set(b[1])) if a[1].get(k) != b[1].get(k)]
            if a[2] != b[2]:
                fields.insert(0, "позиция")
            if fields:
                shown += 1
                print(f"--- {n}: пешка {pid} {a[0]}: различаются {', '.join(fields)}")
                for k in fields[:4]:
                    if k != "позиция":
                        print(f"    {k}: A={a[1].get(k, '')[:160]}")
                        print(f"    {k}: B={b[1].get(k, '')[:160]}")
        if shown == 0:
            print(f"--- {n}: пешки совпадают")

    # statics.txt: статические поля игры и модов с разными значениями у двух игроков.
    if "statics.txt" in za.namelist() and "statics.txt" in zb.namelist():
        def statics(z):
            d = {}
            for l in z.read("statics.txt").decode("utf-8", "replace").splitlines():
                if l and not l.startswith("#") and "=" in l:
                    k, v = l.split("=", 1)
                    d[k] = v
            return d
        sa, sb = statics(za), statics(zb)
        noise = ("Time", "time", "Frame", "frame", "Mouse", "mouse", "scroll", "Scroll", "Hover", "hover", "Steam", "steam", "Profiler", "Perf", "perf", "Log", "log", "Cache", "cache", "Material", "material", "Mat.", "MatPool", "View", "view", "Rect", "Path", "path", "generation", "Debug", "Rand.seed", "Rand.iterations", "Overlay", "overlay", "Hits", "Shadow", "Silhouette", "Graphic", "graphic", "Texture", "texture", "Icon", "icon", "Gizmo", "Architect", "Widget", "Tooltip", "CableRot", "beautyRelevantCells", "Language", "Translat", "Keyed", "Cursor", "cursor")
        diff = [k for k in sorted(set(sa) & set(sb)) if sa[k] != sb[k] and not any(n in k for n in noise)
                and not k.startswith(("RWMLWC|", "HarmonySharedState|"))
                and not (sa[k].startswith("obj:") and sb[k].startswith("obj:"))]
        print(f"--- statics.txt: полей {len(sa)}/{len(sb)}, различаются {len(diff)}")
        for k in diff[:60]:
            print(f"  {k}: A={sa[k][:80]} B={sb[k][:80]}")


if __name__ == "__main__":
    main()
