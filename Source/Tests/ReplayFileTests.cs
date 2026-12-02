using System.IO;
using RWMLWC.Shared;
using RWMLWC.Shared.Protocol;
using Xunit;

namespace RWMLWC.Tests;

public class ReplayFileTests
{
    [Fact]
    public void RoundTrip()
    {
        var f = new ReplayFile
        {
            PlayerId = 2, SessionSeed = 7, BaseTick = 15000, BaseSnapshotId = 5, TickUpTo = 15060, StreamSpeed = 3, SimSpeed = 1,
            Note = "расхождение", BasePacked = new byte[] { 1, 2, 3 },
        };
        f.InitialQueue.Add(ProtocolCodec.EncodeBody(new CommandOrderedMessage { Seq = -1, Tick = 15000, Kind = int.MinValue + 7, Payload = new byte[] { 3 } }));
        f.Messages.Add(ProtocolCodec.EncodeBody(new TickMessage { TickUpTo = 15100, Speed = 3 }));
        f.OwnHashes.Add(ProtocolCodec.EncodeBody(new MapHashMessage { MapId = 0, Tick = 15060, Total = 9 }));
        var ms = new MemoryStream();
        f.Write(ms);
        ms.Position = 0;
        ReplayFile g = ReplayFile.Read(ms);
        Assert.Equal(2, g.PlayerId);
        Assert.Equal(15060, g.TickUpTo);
        Assert.Equal(new byte[] { 1, 2, 3 }, g.BasePacked);
        var cmd = (CommandOrderedMessage)ProtocolCodec.DecodeBody(g.InitialQueue[0]);
        Assert.Equal(int.MinValue + 7, cmd.Kind);
        Assert.Equal(15100, ((TickMessage)ProtocolCodec.DecodeBody(g.Messages[0])).TickUpTo);
        Assert.Equal(9UL, ((MapHashMessage)ProtocolCodec.DecodeBody(g.OwnHashes[0])).Total);
        Assert.Equal("расхождение", g.Note);
    }
}
