using System.Collections.Generic;
using System.Linq;
using RWMLWC.Net;
using RWMLWC.Server;
using RWMLWC.Shared.Protocol;
using Xunit;

namespace RWMLWC.Tests;

/// <summary>v12: скорость, выбранную игроком, сервер ставит всем; пауза от окна остаётся своей.</summary>
public sealed class SpeedChoiceTests
{
    private static (IConnection c, Session s) Join(Session s, string name)
    {
        var (client, server) = InMemoryConnection.CreatePair(name, "server");
        s.Accept(server);
        client.Send(new HelloMessage { PlayerName = name, GameVersion = "1.7.5005", ModListHash = 7 });
        s.Pump();
        return (client, s);
    }

    private static void Speed(Session s, IConnection c, byte speed, bool chosen)
    {
        c.Send(new SpeedRequestMessage { Speed = speed, Explicit = chosen });
        s.Pump();
    }

    [Fact]
    public void LastChosenSpeedAppliesToEveryone()
    {
        var s = new Session(new SessionOptions { StartTick = 100 });
        var (a, _) = Join(s, "A");
        var (b, _) = Join(s, "B");
        Speed(s, a, 1, false);
        Speed(s, b, 1, false);
        Assert.Equal(1, s.Speed);
        Speed(s, b, 3, true); // B выбрал третью — у всех третья (раньше осталась бы первая: наименьшая)
        Assert.Equal(3, s.Speed);
        Speed(s, a, 2, true);
        Assert.Equal(2, s.Speed);
        Speed(s, a, 0, true); // пауза, выбранная игроком, — для всех
        Assert.Equal(0, s.Speed);
        Speed(s, b, 3, true); // снять её может любой
        Assert.Equal(3, s.Speed);
    }

    [Fact]
    public void WindowPauseStaysUntilClosedThenReturnsToChosenSpeed()
    {
        var s = new Session(new SessionOptions { StartTick = 100 });
        var (a, _) = Join(s, "A");
        var (b, _) = Join(s, "B");
        Speed(s, a, 2, true);
        Speed(s, b, 2, false);
        Assert.Equal(2, s.Speed);
        Speed(s, b, 0, false); // у B открыта торговля
        Assert.Equal(0, s.Speed);
        Speed(s, a, 3, true); // A выбирает скорость — пауза окна B остаётся
        Assert.Equal(0, s.Speed);
        Speed(s, b, 2, false); // B закрыл окно и просит прежнюю 2 — получает выбранную 3
        Assert.Equal(3, s.Speed);
    }
}
