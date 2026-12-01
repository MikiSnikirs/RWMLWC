using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RWMLWC.Net;
using RWMLWC.Server;
using RWMLWC.Shared.Protocol;
using Xunit;

namespace RWMLWC.Tests;

/// <summary>Отдающий мир ушёл, не дослав снимок: мир отдаёт другой игрок с миром, копия сервера или ждущему отказ.</summary>
public sealed class SnapshotSenderLeftTests : IDisposable
{
    private const ulong World = 0xBEEF;
    private const int Tick = 20000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rwmlwc-sl-" + Guid.NewGuid().ToString("N"));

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

    private Session NewSession(byte[]? stored = null, List<string>? log = null)
    {
        var store = new SaveStore(_dir);
        if (stored != null) store.Store(World, Tick, stored);
        return new Session(new SessionOptions { StartTick = Tick, Store = store, Dedicated = true }, (log ?? new List<string>()).Add);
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

    private static int RequestWorld(Session s, C joiner, params C[] all)
    {
        joiner.Conn.Send(new CommandMessage { ClientSeq = 1, MapId = ProtocolIds.WorldMapId, Kind = ProtocolIds.RequestWorldSnapshotKind, Required = PermissionLevel.Observer });
        s.Pump();
        foreach (C c in all) c.Drain();
        CommandOrderedMessage order = joiner.Got.OfType<CommandOrderedMessage>().Last(o => o.Kind == ProtocolIds.RequestWorldSnapshotKind);
        return WorldSnapshotOrder.Sender(order.Payload)!.Value;
    }

    [Fact]
    public void AnotherPlayerWithWorldTakesOver()
    {
        Session s = NewSession();
        C a = Join(s, "a", withWorld: true);
        C b = Join(s, "b", withWorld: true);
        C joiner = Join(s, "joiner", withWorld: false);
        int sender = RequestWorld(s, joiner, a, b, joiner);
        C gone = sender == a.Id ? a : b, other = sender == a.Id ? b : a;
        gone.Conn.Close("ушёл");
        s.Pump();
        other.Drain();
        NoticeMessage take = other.Got.OfType<NoticeMessage>().Single(n => n.Code == NoticeCode.SnapshotTakeOver);
        CommandOrderedMessage order = joiner.Got.OfType<CommandOrderedMessage>().Last(o => o.Kind == ProtocolIds.RequestWorldSnapshotKind);
        Assert.Equal(WorldSnapshotOrder.SnapshotId(order.Seq).ToString(), take.Text);
    }

    [Fact]
    public void ServerCopyIsSentWhenNoOneElseHasTheWorld()
    {
        Session s = NewSession(stored: new byte[] { 4, 5, 6 });
        C a = Join(s, "a", withWorld: true);
        C joiner = Join(s, "joiner", withWorld: false);
        Assert.Equal(a.Id, RequestWorld(s, joiner, a, joiner));
        a.Conn.Close("ушёл");
        s.Pump();
        joiner.Drain();
        Assert.Equal(new byte[] { 4, 5, 6 }, joiner.Got.OfType<SnapshotChunkMessage>().Single().Data);
    }

    [Fact]
    public void JoinerIsToldWhenNoSourceIsLeft()
    {
        Session s = NewSession();
        C a = Join(s, "a", withWorld: true);
        C joiner = Join(s, "joiner", withWorld: false);
        RequestWorld(s, joiner, a, joiner);
        a.Conn.Close("ушёл");
        s.Pump();
        joiner.Drain();
        Assert.Contains("подключитесь снова", joiner.Got.OfType<RejectMessage>().Single().Detail);
    }

    [Fact]
    public void FinishedSnapshotIsNotTakenOver()
    {
        Session s = NewSession();
        C a = Join(s, "a", withWorld: true);
        C b = Join(s, "b", withWorld: true);
        C joiner = Join(s, "joiner", withWorld: false);
        int sender = RequestWorld(s, joiner, a, b, joiner);
        C from = sender == a.Id ? a : b, other = sender == a.Id ? b : a;
        int id = WorldSnapshotOrder.SnapshotId(joiner.Got.OfType<CommandOrderedMessage>().Last(o => o.Kind == ProtocolIds.RequestWorldSnapshotKind).Seq);
        from.Conn.Send(new SnapshotChunkMessage { SnapshotId = id, MapId = ProtocolIds.WorldMapId, Tick = Tick, ChunkIndex = 0, ChunkCount = 1, Data = new byte[] { 1 } });
        s.Pump();
        from.Conn.Close("ушёл");
        s.Pump();
        other.Drain();
        Assert.DoesNotContain(other.Got.OfType<NoticeMessage>(), n => n.Code == NoticeCode.SnapshotTakeOver);
    }
}
