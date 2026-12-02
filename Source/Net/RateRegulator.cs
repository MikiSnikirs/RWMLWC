using System;

namespace RWMLWC.Net;

/// <summary>
/// Решение регулятора скорости отправки (Steam-соединения, SendRateControl в клиенте). Раз в 500 мс, пока канал
/// нагружен: доставка пакетов ≥ 98 % и пинг не выше минимального + 40 мс — скорость ×1,25; доставка &lt; 95 % или пинг
/// выше минимального + 120 мс (очередь в роутере) — ×0,7. Отдельно от Steam — чтобы проверять юнит-тестами.
/// </summary>
public static class RateRegulator
{
    public const int MinBytes = 256 * 1024;
    public const int MaxBytes = 16 * 1024 * 1024;

    /// <param name="qualityLocal">Доля доставленных пакетов (0..1), -1 — не измерено.</param>
    public static int Next(int rate, float qualityLocal, float qualityRemote, int ping, int minPing)
    {
        float q = Math.Min(qualityLocal < 0 ? 1f : qualityLocal, qualityRemote < 0 ? 1f : qualityRemote);
        int basePing = minPing == int.MaxValue ? ping : minPing;
        if (q < 0.95f || (ping > 0 && ping > basePing + 120))
            return Math.Max(MinBytes, (int)(rate * 0.7));
        if (q >= 0.98f && (ping <= 0 || ping <= basePing + 40))
            return Math.Min(MaxBytes, (int)(rate * 1.25));
        return rate;
    }
}
