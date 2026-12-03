using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RWMLWC.Net;
using RWMLWC.Server;
using RWMLWC.Shared.Protocol;
using Xunit;

namespace RWMLWC.Tests;

/// <summary>v19: «раздать мой мир» (редактор пешек) — общий снимок, отдающий — попросивший.</summary>
public sealed class ShareWorldTests : IDisposable
{
    private const ulong World = 0xBEEF;
    private const int Tick = 20000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rwmlwc-sw-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class C
    {
        public readonly IConnection Conn;
        public readonly List<Message> Got = new();
        public C(IConnection conn) => Conn = conn;
        public void Drain() { while (Conn.TryReceive(out Message m)) Got.Add(m); }
        public int Id => Got.OfType<WelcomeMessage>().First().PlayerId;
    }

    private static C Join(Session s, string name, bool withWorld)
    {
        var (client, server) = InMemoryConnection.CreatePair(name, "server");
        s.Accept(server);
        client.Send(new HelloMessage { PlayerName = name, GameVersion = "1.7.5005", ModListHash = 7, SaveWorldId = withWorld ? World : 0, SaveTick = withWorld ? Tick : 0 });
        s.Pump();
        var c = new C(client);
        c.Drain();
        return c;
    }

    private Session NewSession() =>
        new Session(new SessionOptions { StartTick = Tick, Store = new SaveStore(_dir), Dedicated = true }, new List<string>().Add);

    [Fact]
    public void SharerSendsTheWorldToEveryone()
    {
        Session s = NewSession();
        C a = Join(s, "a", withWorld: true);
        C b = Join(s, "b", withWorld: true);
        foreach (C sharer in new[] { a, b })
        {
            sharer.Conn.Send(new CommandMessage { ClientSeq = 5, MapId = ProtocolIds.WorldMapId, Kind = ProtocolIds.ShareWorldKind, Required = PermissionLevel.Observer });
            s.Pump();
            a.Drain();
            b.Drain();
            CommandOrderedMessage order = a.Got.OfType<CommandOrderedMessage>().Last();
            Assert.Equal(ProtocolIds.RequestWorldSnapshotKind, order.Kind);
            Assert.Equal(sharer.Id, WorldSnapshotOrder.Sender(order.Payload));
            Assert.Equal(order.Seq, b.Got.OfType<CommandOrderedMessage>().Last().Seq);
            // Сама команда «раздать» не рассылается.
            Assert.DoesNotContain(b.Got.OfType<CommandOrderedMessage>(), o => o.Kind == ProtocolIds.ShareWorldKind);
            // Отдающий дослал снимок — следующий заказ возможен.
            sharer.Conn.Send(new SnapshotChunkMessage { SnapshotId = WorldSnapshotOrder.SnapshotId(order.Seq), MapId = ProtocolIds.WorldMapId, Tick = Tick, ChunkIndex = 0, ChunkCount = 1, Data = new byte[] { 1 } });
            s.Pump();
        }
    }

    [Fact]
    public void PlayerWithoutWorldCannotShare()
    {
        Session s = NewSession();
        C a = Join(s, "a", withWorld: true);
        C joiner = Join(s, "joiner", withWorld: false);
        a.Drain();
        int before = a.Got.OfType<CommandOrderedMessage>().Count(o => o.Kind == ProtocolIds.RequestWorldSnapshotKind);
        joiner.Conn.Send(new CommandMessage { ClientSeq = 1, MapId = ProtocolIds.WorldMapId, Kind = ProtocolIds.ShareWorldKind, Required = PermissionLevel.Observer });
        s.Pump();
        a.Drain();
        Assert.Equal(before, a.Got.OfType<CommandOrderedMessage>().Count(o => o.Kind == ProtocolIds.RequestWorldSnapshotKind));
    }
}
