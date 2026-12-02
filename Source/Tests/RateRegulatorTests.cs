using System;
using RWMLWC.Net;
using Xunit;

namespace RWMLWC.Tests;

/// <summary>Регулятор скорости Steam на модели узкого канала: очередь в роутере растит пинг, переполнение — потери.</summary>
public class RateRegulatorTests
{
    // Канал: пропускная способность capacity байт/с, буфер роутера bufferMs, базовый пинг basePing.
    private static (int finalRate, double avgRate, int maxPing, double avgLoss) Simulate(int capacity, int bufferMs, int basePing, int seconds, double randomLoss = 0)
    {
        var rnd = new Random(7);
        int rate = 1024 * 1024;
        double queue = 0; // байт в очереди роутера
        int minPing = int.MaxValue, maxPing = 0;
        double sumRate = 0, sumLoss = 0;
        int steps = seconds * 2;
        for (int i = 0; i < steps; i++)
        {
            double dt = 0.5;
            double sent = rate * dt;
            double outBytes = capacity * dt;
            queue += sent - outBytes;
            double lost = 0;
            double cap = capacity * bufferMs / 1000.0;
            if (queue > cap) { lost = queue - cap; queue = cap; }
            if (queue < 0) queue = 0;
            double loss = Math.Min(1, lost / Math.Max(1, sent) + randomLoss * rnd.NextDouble() * 2);
            int ping = basePing + (int)(queue / capacity * 1000);
            if (ping < minPing) minPing = ping;
            maxPing = Math.Max(maxPing, ping);
            float quality = (float)(1 - loss);
            rate = RateRegulator.Next(rate, quality, quality, ping, minPing);
            if (i >= steps / 2) { sumRate += rate; sumLoss += loss; }
        }
        return (rate, sumRate / (steps - steps / 2), maxPing, sumLoss / (steps - steps / 2));
    }

    [Theory]
    [InlineData(512 * 1024, 200, 50)]
    [InlineData(2 * 1024 * 1024, 200, 50)]
    [InlineData(5 * 1024 * 1024, 300, 30)]
    [InlineData(10 * 1024 * 1024, 100, 80)]
    public void StaysNearCapacityOfNarrowLink(int capacity, int bufferMs, int basePing)
    {
        var r = Simulate(capacity, bufferMs, basePing, 120);
        // Во второй половине средняя скорость — между 50 % и 130 % канала, потерь в среднем меньше 10 %.
        Assert.InRange(r.avgRate, capacity * 0.5, capacity * 1.3);
        Assert.True(r.avgLoss < 0.10, $"потери {r.avgLoss:P1}");
    }

    [Fact]
    public void FastCleanLinkGrowsToCap()
    {
        var r = Simulate(100 * 1024 * 1024, 200, 20, 60);
        Assert.Equal(RateRegulator.MaxBytes, r.finalRate);
    }

    [Fact]
    public void NeverBelowFloor()
    {
        Assert.Equal(RateRegulator.MinBytes, RateRegulator.Next(RateRegulator.MinBytes, 0.5f, 0.5f, 500, 50));
    }
}
