using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RWMLWC.Net;
using RWMLWC.Server;
using RWMLWC.Shared;
using RWMLWC.Shared.Protocol;
using Xunit;

namespace RWMLWC.Tests;

/// <summary>Список модов сессии: сервер запоминает его, отдаёт в отказе и хранит после перезапуска.</summary>
public sealed class SessionModListTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "rwmlwc-mods-" + Guid.NewGuid().ToString("N"), "session.json");

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_path)!, true); } catch { }
    }

    private Session NewSession() => new(new SessionOptions { State = new SessionStateFile(_path) });

    private static readonly List<string> ListA = new() { "brrainz.harmony", "ludeon.rimworld", "mod.a", "mod.b" };
    private static readonly List<string> ListB = new() { "brrainz.harmony", "ludeon.rimworld", "mod.b", "mod.a", "mod.c" };

    private static (IConnection conn, List<Message> got) Join(Session s, string name, List<string> mods)
    {
        var (client, server) = InMemoryConnection.CreatePair(name, "server");
        s.Accept(server);
        client.Send(new HelloMessage { PlayerName = name, GameVersion = "1.7.5005", ModListHash = (ulong)string.Join("|", mods).GetHashCode(), ModIds = mods });
        s.Pump();
        var got = new List<Message>();
        while (client.TryReceive(out Message m)) got.Add(m);
        return (client, got);
    }

    [Fact]
    public void MismatchRejectCarriesSessionListAndDiff()
    {
        Session s = NewSession();
        Join(s, "A", ListA);
        var (_, got) = Join(s, "B", ListB);
        var reject = Assert.IsType<RejectMessage>(Assert.Single(got));
        Assert.Equal(RejectReason.ModListMismatch, reject.Reason);
        Assert.Equal(ListA, reject.ModIds);
        Assert.Contains("лишние: 1", reject.Detail);
        Assert.Contains("другой порядок", reject.Detail);
    }

    [Fact]
    public void ListSurvivesRestartAndCanBeReset()
    {
        Session s1 = NewSession();
        var (a, _) = Join(s1, "A", ListA);
        a.Close("ушёл");
        s1.Pump();

        Session s2 = NewSession(); // перезапуск: первым входит игрок с другим списком — отказ, список прежний
        var (_, got) = Join(s2, "B", ListB);
        Assert.Equal(ListA, Assert.IsType<RejectMessage>(Assert.Single(got)).ModIds);
        Assert.Equal(ListA, s2.ModList!.Value.Ids);

        s2.ResetModList();
        var (_, got2) = Join(s2, "B", ListB);
        Assert.IsType<WelcomeMessage>(got2[0]);
        Assert.Equal(ListB, NewSession().ModList!.Value.Ids);
    }

    [Fact]
    public void RejectWithModsRoundTrips()
    {
        var msg = new RejectMessage { Reason = RejectReason.ModListMismatch, Detail = "x", ModIds = ListA };
        var back = Assert.IsType<RejectMessage>(ProtocolCodec.DecodeBody(ProtocolCodec.EncodeBody(msg)));
        Assert.Equal(ListA, back.ModIds);
        var plain = Assert.IsType<RejectMessage>(ProtocolCodec.DecodeBody(ProtocolCodec.EncodeBody(new RejectMessage { Detail = "y" })));
        Assert.Empty(plain.ModIds);
    }

    [Fact]
    public void DiffFindsMissingExtraAndOrder()
    {
        ModListDiff d = ModListDiff.Compare(ListA, ListB);
        Assert.Empty(d.Missing);
        Assert.Equal(new[] { "mod.c" }, d.Extra);
        Assert.True(d.OrderDiffers);
        Assert.True(ModListDiff.Compare(ListA, ListA).Same);
    }
}
