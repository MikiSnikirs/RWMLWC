using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using RWMLWC.Net;
using RWMLWC.Shared.Protocol;
using Steamworks;

namespace RWMLWC.Client.Net;

/// <summary>
/// Соединение поверх Steam Networking Sockets (P2P через релей Valve). Одно сообщение Steam —
/// одно сообщение протокола (тип + тело, без префикса длины), все надёжные и упорядоченные.
/// Приём — из фонового потока <see cref="SteamNet"/>, состояние — из обратного вызова Steam.
/// </summary>
public sealed class SteamConnection : ConnectionBase
{
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _remote;
    // Свои очереди отправки: когда буфер Steam полон (k_EResultLimitExceeded), сообщение ждёт
    // следующего прохода потока приёма, а не теряется. Управляющие (команды, тики, хеши, пинг) и объёмные
    // (куски снимка, отчёта) — раздельно и по разным полосам Steam: раньше команды стояли в одной очереди за
    // снимком мира (6,6 МБ при 1 МиБ/с — до нескольких секунд задержки и пинга).
    private readonly ConcurrentQueue<byte[]> _outbox = new();
    private readonly ConcurrentQueue<byte[]> _bulkOutbox = new();

    /// <summary>Полосы Steam: 0 — управление (высший приоритет), 1 — объёмные данные.</summary>
    internal const int ControlLane = 0, BulkLane = 1;

    /// <summary>Объёмных данных в буфере Steam не больше этого: место под управляющие сообщения остаётся всегда.</summary>
    private const int BulkInFlightBytes = 1024 * 1024;

    private readonly SendRateControl _rate = new();

    /// <summary>Текущая скорость отправки, байт/с (для проверок и панели).</summary>
    internal int SendRate => _rate.Rate;
    private bool _lanes;

    internal SteamConnection(HSteamNetConnection handle, string remote)
    {
        Handle = handle;
        _remote = remote;
    }

    internal HSteamNetConnection Handle { get; }

    public override string Remote => _remote;

    /// <summary>Завершается, когда Steam перевёл соединение в состояние «соединено».</summary>
    public Task Connected => _connected.Task;

    public override void Send(Message message)
    {
        if (!IsOpen) return;
        byte[] body = ProtocolCodec.EncodeBody(message);
        if (body.Length > Constants.k_cbMaxSteamNetworkingSocketsMessageSizeSend)
        {
            Close($"сообщение {message.Type} ({body.Length} байт) больше предела Steam");
            return;
        }
        (message.Type == MessageType.SnapshotChunk ? _bulkOutbox : _outbox).Enqueue(body);
        SteamNet.WakePoll();
    }

    /// <summary>Отдать Steam очередь отправки, пока он принимает. Вызывается только потоком <see cref="SteamNet"/>.</summary>
    internal int Flush()
    {
        lock (_io) return FlushCore(closing: false);
    }

    // Поток SteamNet и главный поток (закрытие, обратный вызов состояния) не должны отправлять и принимать одновременно.
    private readonly object _io = new();

    /// <summary>Настроить полосы (вызывает SteamNet при регистрации соединения).</summary>
    internal void ConfigureLanes()
    {
        EResult r = SteamNetworkingSockets.ConfigureConnectionLanes(Handle, 2, new[] { 0, 1 }, new ushort[] { 1, 1 });
        _lanes = r == EResult.k_EResultOK;
        if (!_lanes) Verse.Log.Warning("[RWMLWC] Steam: полосы не настроены (" + r + "), снимок идёт общей очередью");
    }

    private int FlushCore(bool closing)
    {
        int sent = FlushControl(closing);
        if (!_bulkOutbox.IsEmpty || _rate.Active) sent += FlushBulk(closing);
        return sent;
    }

    private int FlushBulk(bool closing)
    {
        if (!IsOpen && !closing) return 0;
        var status = new SteamNetConnectionRealTimeStatus_t();
        var lane = new SteamNetConnectionRealTimeLaneStatus_t();
        if (SteamNetworkingSockets.GetConnectionRealTimeStatus(Handle, ref status, 0, ref lane) != EResult.k_EResultOK) return 0;
        int newRate = _rate.Update(status, !_bulkOutbox.IsEmpty, Remote);
        if (newRate > 0) SteamNet.SetSendRate(Handle, newRate);
        int sent = 0;
        long inFlight = (long)status.m_cbPendingReliable + status.m_cbSentUnackedReliable;
        while (inFlight < BulkInFlightBytes && _bulkOutbox.TryPeek(out byte[]? body))
        {
            EResult r = _lanes ? SendOnLane(body, BulkLane) : SendPlain(body);
            if (r == EResult.k_EResultLimitExceeded) break;
            if (r != EResult.k_EResultOK)
            {
                if (!closing) Close("Steam: отправка не удалась: " + r);
                break;
            }
            _bulkOutbox.TryDequeue(out _);
            _rate.NoteQueued(body.Length);
            inFlight += body.Length;
            sent++;
        }
        return sent;
    }

    private EResult SendPlain(byte[] body)
    {
        GCHandle pin = GCHandle.Alloc(body, GCHandleType.Pinned);
        try
        {
            // Без Nagle: команды и тики уходят сразу, а не копятся до 5 мс.
            return SteamNetworkingSockets.SendMessageToConnection(Handle, pin.AddrOfPinnedObject(), (uint)body.Length,
                Constants.k_nSteamNetworkingSend_ReliableNoNagle, out _);
        }
        finally
        {
            pin.Free();
        }
    }

    private static readonly int OffData = (int)Marshal.OffsetOf<SteamNetworkingMessage_t>(nameof(SteamNetworkingMessage_t.m_pData));
    private static readonly int OffConn = (int)Marshal.OffsetOf<SteamNetworkingMessage_t>(nameof(SteamNetworkingMessage_t.m_conn));
    private static readonly int OffFlags = (int)Marshal.OffsetOf<SteamNetworkingMessage_t>(nameof(SteamNetworkingMessage_t.m_nFlags));
    private static readonly int OffLane = (int)Marshal.OffsetOf<SteamNetworkingMessage_t>(nameof(SteamNetworkingMessage_t.m_idxLane));

    /// <summary>Отправка в заданную полосу: только через SendMessages (у SendMessageToConnection полосы нет).</summary>
    private EResult SendOnLane(byte[] body, int lane)
    {
        nint msg = SteamNetworkingUtils.AllocateMessage(body.Length);
        if (msg == 0) return EResult.k_EResultFail;
        nint data = Marshal.ReadIntPtr(msg, OffData);
        Marshal.Copy(body, 0, data, body.Length);
        Marshal.WriteInt32(msg, OffConn, (int)Handle.m_HSteamNetConnection);
        Marshal.WriteInt32(msg, OffFlags, Constants.k_nSteamNetworkingSend_ReliableNoNagle);
        Marshal.WriteInt16(msg, OffLane, (short)lane);
        var result = new long[1];
        SteamNetworkingSockets.SendMessages(1, new[] { msg }, result); // Steam освобождает сообщение сам
        return result[0] >= 0 ? EResult.k_EResultOK : (EResult)(int)(-result[0]);
    }

    private int FlushControl(bool closing)
    {
        int sent = 0;
        while ((IsOpen || closing) && _outbox.TryPeek(out byte[]? body))
        {
            EResult r = SendPlain(body); // полоса 0
            if (r == EResult.k_EResultLimitExceeded) break; // буфер полон — повтор на следующем проходе
            if (r != EResult.k_EResultOK)
            {
                if (!closing) Close("Steam: отправка не удалась: " + r);
                break;
            }
            _outbox.TryDequeue(out _);
            sent++;
        }
        return sent;
    }

    /// <summary>Забрать пришедшие сообщения. Возвращает число прочитанных.</summary>
    internal int Poll(nint[] scratch)
    {
        lock (_io) return PollCore(scratch);
    }

    private int PollCore(nint[] scratch)
    {
        if (!IsOpen) return 0;
        int n = SteamNetworkingSockets.ReceiveMessagesOnConnection(Handle, scratch, scratch.Length);
        for (int i = 0; i < n; i++)
        {
            byte[] data;
            try
            {
                SteamNetworkingMessage_t msg = SteamNetworkingMessage_t.FromIntPtr(scratch[i]);
                data = new byte[msg.m_cbSize];
                Marshal.Copy(msg.m_pData, data, 0, msg.m_cbSize);
            }
            finally
            {
                SteamNetworkingMessage_t.Release(scratch[i]);
            }
            try
            {
                Deliver(ProtocolCodec.DecodeBody(data));
            }
            catch (ProtocolException e)
            {
                Close("ошибка протокола: " + e.Message);
                // Остальные сообщения пакета освобождаем без разбора.
                for (int j = i + 1; j < n; j++) SteamNetworkingMessage_t.Release(scratch[j]);
                return n;
            }
        }
        return Math.Max(n, 0);
    }

    internal void OnState(ESteamNetworkingConnectionState state, string endDebug)
    {
        switch (state)
        {
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected:
                _connected.TrySetResult();
                // Маршрут (релеи Valve или напрямую) Steam выбирает в первые секунды — смотрим через 5 с.
                _ = Task.Delay(5000).ContinueWith(_ =>
                {
                    if (IsOpen) Verse.Log.Message($"[RWMLWC] Steam {Remote}: маршрут — {SteamNet.RouteSummary(Handle)}");
                });
                break;
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
                // Сначала забрать то, что успело прийти: перед закрытием сервер шлёт Reject с причиной отказа.
                var scratch = new nint[32];
                while (Poll(scratch) > 0) { }
                Close("удалённая сторона закрыла: " + endDebug);
                break;
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
                Close("Steam: проблема со связью: " + endDebug);
                break;
        }
    }

    protected override void OnClose(string reason)
    {
        _connected.TrySetException(new ConnectionClosedException(reason));
        // Отдать Steam то, что лежит в очереди (например, Reject перед закрытием): с linger Steam доставит это до разрыва.
        lock (_io) FlushCore(closing: true);
        SteamNet.Forget(this);
        SteamNetworkingSockets.CloseConnection(Handle, 0, reason.Length > 120 ? reason[..120] : reason, true);
    }
}
