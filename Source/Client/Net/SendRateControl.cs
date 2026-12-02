using System;
using System.Diagnostics;
using Steamworks;

namespace RWMLWC.Client.Net;

/// <summary>
/// Скорость отправки Steam-соединения под канал. У сокетов Steam нет своей оценки канала: скорость фиксирована
/// настройками SendRateMin/Max (steamnetworkingtypes.h, Valve). Пока идут объёмные данные (снимок мира), раз в
/// 500 мс смотрим доставку пакетов (качество связи с обеих сторон) и пинг: связь чистая и пинг не вырос —
/// скорость ×1,25; потери или пинг вырос (очередь в роутере) — ×0,7. Начало — 1 МиБ/с, как было раньше.
/// </summary>
internal sealed class SendRateControl
{
    public const int StartBytes = 1024 * 1024;
    public const int MinBytes = 256 * 1024;
    public const int MaxBytes = 16 * 1024 * 1024;

    private const long IntervalMs = 500;

    private int _rate = StartBytes;
    private int _minPing = int.MaxValue;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastMs;
    private long _queuedBytes;
    private long _startMs = -1;
    private int _peak;

    /// <summary>Идёт или только что закончилась передача объёмных данных.</summary>
    public bool Active => _startMs >= 0;

    public int Rate => _rate;

    public void NoteQueued(int bytes)
    {
        if (_startMs < 0)
        {
            _startMs = _clock.ElapsedMilliseconds;
            _queuedBytes = 0;
            _peak = _rate;
        }
        _queuedBytes += bytes;
    }

    /// <summary>Новая скорость, байт/с, если её надо поставить; иначе 0.</summary>
    public int Update(in SteamNetConnectionRealTimeStatus_t s, bool bulkWaiting, string remote)
    {
        if (s.m_nPing > 0 && s.m_nPing < _minPing) _minPing = s.m_nPing;
        long now = _clock.ElapsedMilliseconds;
        if (now - _lastMs < IntervalMs) return 0;
        _lastMs = now;
        long pending = (long)s.m_cbPendingReliable + s.m_cbSentUnackedReliable;
        if (!bulkWaiting && pending < 16 * 1024)
        {
            if (_startMs >= 0)
            {
                double sec = Math.Max(0.001, (now - _startMs) / 1000.0);
                Verse.Log.Message($"[RWMLWC] Steam {remote}: отправлено {_queuedBytes / 1048576.0:F1} МиБ за {sec:F1} с "
                    + $"({_queuedBytes / 1048576.0 / sec:F1} МиБ/с), скорость до {_peak / 1048576.0:F1} МиБ/с, пинг {s.m_nPing} мс (мин. {_minPing})");
                _startMs = -1;
            }
            return 0; // канал не нагружен — оценивать нечего
        }
        int next = Next(_rate, s.m_flConnectionQualityLocal, s.m_flConnectionQualityRemote, s.m_nPing, _minPing);
        if (next == _rate) return 0;
        _rate = next;
        if (_rate > _peak) _peak = _rate;
        return _rate;
    }

    /// <summary>Одно решение регулятора (отдельно — для юнит-проверок).</summary>
    internal static int Next(int rate, float qualityLocal, float qualityRemote, int ping, int minPing)
    {
        // Качество: доля доставленных пакетов, -1 — ещё не измерено.
        float q = Math.Min(qualityLocal < 0 ? 1f : qualityLocal, qualityRemote < 0 ? 1f : qualityRemote);
        int basePing = minPing == int.MaxValue ? ping : minPing;
        if (q < 0.95f || (ping > 0 && ping > basePing + 120))
            return Math.Max(MinBytes, (int)(rate * 0.7));
        if (q >= 0.98f && (ping <= 0 || ping <= basePing + 40))
            return Math.Min(MaxBytes, (int)(rate * 1.25));
        return rate;
    }
}
