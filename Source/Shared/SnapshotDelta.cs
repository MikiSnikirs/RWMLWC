using System;
using System.Collections.Generic;
using System.IO;

namespace RWMLWC.Shared;

/// <summary>
/// Разница двух сейвов по строкам (сейв — XML, между двумя снимками одного мира меняется малая часть строк).
/// Формат: последовательность операций; 0 — «скопировать N строк основы с номера S» (int32 S, int32 N);
/// 1 — «вставить байты» (int32 длина, байты). Замер на мире сборки (38 МиБ): разница 2,6–3,9 МиБ, после сжатия
/// 0,45–0,6 МиБ против 5,6–6,3 МиБ полного снимка.
/// </summary>
public static class SnapshotDelta
{
    private const byte OpCopy = 0, OpInsert = 1;

    public static byte[] Make(byte[] baseRaw, byte[] newRaw)
    {
        List<(int s, int e)> ol = Lines(baseRaw), nl = Lines(newRaw);
        var index = new Dictionary<ulong, List<int>>(ol.Count);
        for (int i = 0; i < ol.Count; i++)
        {
            ulong h = Hash(baseRaw, ol[i]);
            if (!index.TryGetValue(h, out List<int>? list)) index[h] = list = new List<int>(1);
            if (list.Count < 8) list.Add(i);
        }
        using var ms = new MemoryStream(newRaw.Length / 8 + 1024);
        var w = new BinaryWriter(ms);
        var ins = new MemoryStream();
        int expect = -1, runStart = -1, runLen = 0;
        void FlushRun()
        {
            if (runLen == 0) return;
            w.Write(OpCopy); w.Write(runStart); w.Write(runLen);
            runLen = 0;
        }
        void FlushInsert()
        {
            if (ins.Length == 0) return;
            w.Write(OpInsert); w.Write((int)ins.Length); w.Write(ins.GetBuffer(), 0, (int)ins.Length);
            ins.SetLength(0);
        }
        for (int j = 0; j < nl.Count; j++)
        {
            int match = -1;
            if (expect >= 0 && expect < ol.Count && Same(baseRaw, ol[expect], newRaw, nl[j])) match = expect;
            else if (index.TryGetValue(Hash(newRaw, nl[j]), out List<int>? cands))
                foreach (int c in cands)
                    if (Same(baseRaw, ol[c], newRaw, nl[j])) { match = c; break; }
            if (match >= 0)
            {
                FlushInsert();
                if (runLen > 0 && match == runStart + runLen) runLen++;
                else { FlushRun(); runStart = match; runLen = 1; }
                expect = match + 1;
            }
            else
            {
                FlushRun();
                ins.Write(newRaw, nl[j].s, nl[j].e - nl[j].s);
                if (expect >= 0) expect++;
            }
        }
        FlushRun();
        FlushInsert();
        w.Flush();
        return ms.ToArray();
    }

    public static byte[] Apply(byte[] baseRaw, byte[] delta)
    {
        List<(int s, int e)> ol = Lines(baseRaw);
        using var output = new MemoryStream(baseRaw.Length + delta.Length);
        var r = new BinaryReader(new MemoryStream(delta));
        while (r.BaseStream.Position < delta.Length)
        {
            byte op = r.ReadByte();
            if (op == OpCopy)
            {
                int start = r.ReadInt32(), count = r.ReadInt32();
                if (start < 0 || count <= 0 || start + count > ol.Count) throw new InvalidDataException("разница снимка: строки вне основы");
                int a = ol[start].s, b = ol[start + count - 1].e;
                output.Write(baseRaw, a, b - a);
            }
            else if (op == OpInsert)
            {
                int len = r.ReadInt32();
                if (len < 0 || len > delta.Length) throw new InvalidDataException("разница снимка: неверная длина вставки");
                output.Write(r.ReadBytes(len));
            }
            else
            {
                throw new InvalidDataException("разница снимка: неизвестная операция " + op);
            }
        }
        return output.ToArray();
    }

    /// <summary>FNV-1a 64 всего массива — проверка, что основа и результат у получателя те же, что у отдающего.</summary>
    public static ulong Hash(byte[] data)
    {
        ulong h = 1469598103934665603UL;
        foreach (byte b in data) { h ^= b; h *= 1099511628211UL; }
        return h;
    }

    private static List<(int s, int e)> Lines(byte[] b)
    {
        var lines = new List<(int, int)>(b.Length / 40 + 16);
        int s = 0;
        for (int i = 0; i < b.Length; i++)
            if (b[i] == (byte)'\n') { lines.Add((s, i + 1)); s = i + 1; }
        if (s < b.Length) lines.Add((s, b.Length));
        return lines;
    }

    private static ulong Hash(byte[] b, (int s, int e) r)
    {
        ulong h = 1469598103934665603UL;
        for (int i = r.s; i < r.e; i++) { h ^= b[i]; h *= 1099511628211UL; }
        return h;
    }

    private static bool Same(byte[] a, (int s, int e) ra, byte[] b, (int s, int e) rb)
    {
        int n = ra.e - ra.s;
        return n == rb.e - rb.s && a.AsSpan(ra.s, n).SequenceEqual(b.AsSpan(rb.s, n));
    }
}
