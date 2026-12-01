using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RWMLWC.Net;
using RWMLWC.Server;
using RWMLWC.Shared;
using RWMLWC.Shared.Protocol;
using Xunit;

namespace RWMLWC.Tests;

/// <summary>Настройки модов сверяются при входе: хозяин — тот, кто задал список модов (v11).</summary>
public sealed class SessionModConfigTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "rwmlwc-cfg-" + Guid.NewGuid().ToString("N"), "session.json");

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_path)!, true); } catch { }
    }

    private Session NewSession() => new(new SessionOptions { State = new SessionStateFile(_path) });

    private static readonly List<string> Mods = new() { "brrainz.harmony", "ludeon.rimworld", "mod.a" };

    private static byte[] Cfg(params (string name, string? text)[] files) =>
        ModConfigPack.Pack(files.Select(f => (f.name, f.text == null ? null : Encoding.UTF8.GetBytes(f.text))).ToList());

    private static List<Message> Join(Session s, string name, byte[] configs, bool accept = false)
    {
        var (client, server) = InMemoryConnection.CreatePair(name, "server");
        s.Accept(server);
        client.Send(new HelloMessage { PlayerName = name, GameVersion = "1.7.5005", ModListHash = 7, ModIds = Mods, ModConfigs = configs, AcceptConfigDiff = accept });
        s.Pump();
        var got = new List<Message>();
        while (client.TryReceive(out Message m)) got.Add(m);
        return got;
    }

    [Fact]
    public void DifferentConfigsAreRejectedWithTheOwnersFiles()
    {
        Session s = NewSession();
        Join(s, "Miki", Cfg(("Mod_A.xml", "a1"), ("Mod_B.xml", "b1"), ("Mod_C.xml", null)));
        List<Message> got = Join(s, "Друг", Cfg(("Mod_A.xml", "a1"), ("Mod_B.xml", "b2"), ("Mod_C.xml", "c2"), ("Mod_Other.xml", "x")));
        var reject = Assert.IsType<RejectMessage>(Assert.Single(got));
        Assert.Equal(RejectReason.ModConfigMismatch, reject.Reason);
        var files = ModConfigPack.Unpack(reject.ModConfigs);
        Assert.Equal(new[] { "Mod_B.xml", "Mod_C.xml" }, files.Select(f => f.name));
        Assert.Equal("b1", Encoding.UTF8.GetString(files[0].content!));
        Assert.Null(files[1].content); // у хозяина файла нет — у друга будет удалён
    }

    [Fact]
    public void SameConfigsOrAcceptedDiffEnter()
    {
        Session s = NewSession();
        Join(s, "Miki", Cfg(("Mod_A.xml", "a1")));
        Assert.IsType<WelcomeMessage>(Join(s, "Друг", Cfg(("Mod_A.xml", "a1")))[0]);
        Assert.IsType<WelcomeMessage>(Join(s, "Третий", Cfg(("Mod_A.xml", "zz")), accept: true)[0]);
    }

    [Fact]
    public void OwnerUpdatesConfigsAndTheySurviveRestart()
    {
        Session s1 = NewSession();
        var first = Join(s1, "Miki", Cfg(("Mod_A.xml", "a1")));
        Assert.IsType<WelcomeMessage>(first[0]);

        Session s2 = NewSession(); // перезапуск сервера
        Assert.Equal("Miki", s2.ConfigOwner);
        Assert.IsType<WelcomeMessage>(Join(s2, "Miki", Cfg(("Mod_A.xml", "a2")))[0]); // хозяин поменял настройки
        var reject = Assert.IsType<RejectMessage>(Join(s2, "Друг", Cfg(("Mod_A.xml", "a1")))[0]);
        Assert.Equal("a2", Encoding.UTF8.GetString(ModConfigPack.Unpack(reject.ModConfigs).Single().content!));
    }
}
