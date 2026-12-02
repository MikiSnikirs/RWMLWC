using System;
using System.Linq;
using System.Text;
using RWMLWC.Shared;
using Xunit;

namespace RWMLWC.Tests;

public class SnapshotDeltaTests
{
    private static byte[] Save(int seed, int lines, Func<int, int, string>? change = null)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\"?>\n<savegame>\n");
        for (int i = 0; i < lines; i++) sb.Append(change?.Invoke(i, seed) ?? $"\t<li><id>Thing{i}</id><pos>({i % 250}, 0, {i / 250})</pos></li>\n");
        sb.Append("</savegame>");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    [Fact]
    public void RoundTripWithChangesInsertsAndDeletes()
    {
        byte[] a = Save(0, 20000);
        var rnd = new Random(5);
        byte[] b = Save(1, 20500, (i, _) => i % 97 == 0 ? $"\t<li><id>Thing{i}</id><pos>({rnd.Next(250)}, 0, 1)</pos><hp>{i}</hp></li>\n"
            : i % 1013 == 0 ? "" : $"\t<li><id>Thing{i}</id><pos>({i % 250}, 0, {i / 250})</pos></li>\n");
        byte[] d = SnapshotDelta.Make(a, b);
        Assert.Equal(b, SnapshotDelta.Apply(a, d));
        Assert.True(d.Length < b.Length / 10, $"разница {d.Length} из {b.Length}");
    }

    [Fact]
    public void UnrelatedAndEmptyInputs()
    {
        byte[] a = Encoding.UTF8.GetBytes("x\ny\n");
        byte[] b = Encoding.UTF8.GetBytes("completely\ndifferent");
        Assert.Equal(b, SnapshotDelta.Apply(a, SnapshotDelta.Make(a, b)));
        Assert.Equal(Array.Empty<byte>(), SnapshotDelta.Apply(a, SnapshotDelta.Make(a, Array.Empty<byte>())));
        Assert.Equal(b, SnapshotDelta.Apply(Array.Empty<byte>(), SnapshotDelta.Make(Array.Empty<byte>(), b)));
    }

    [Fact]
    public void WrongBaseIsDetectedByHash()
    {
        byte[] a = Save(0, 1000), b = Save(1, 1000, (i, _) => i == 500 ? "<changed/>\n" : null);
        byte[] d = SnapshotDelta.Make(a, b);
        byte[] other = Save(0, 1001);
        byte[] wrong;
        try { wrong = SnapshotDelta.Apply(other, d); } catch (System.IO.InvalidDataException) { return; }
        Assert.NotEqual(SnapshotDelta.Hash(b), SnapshotDelta.Hash(wrong));
    }
}
