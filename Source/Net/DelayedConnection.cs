using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using RWMLWC.Shared.Protocol;

namespace RWMLWC.Net;

/// <summary>
/// Только для проверок: соединение, которое отдаёт отправленные сообщения с задержкой, сохраняя порядок —
/// как игрок через интернет. Включает сервер по переменной окружения RWMLWC_TEST_DELAY_MS.
/// </summary>
public sealed class DelayedConnection : IConnection
{
    private readonly IConnection _inner;
    private readonly TimeSpan _delay;
    private readonly Channel<(DateTime due, Message message)> _queue = Channel.CreateUnbounded<(DateTime, Message)>(new UnboundedChannelOptions { SingleReader = true });

    public DelayedConnection(IConnection inner, TimeSpan delay)
    {
        _inner = inner;
        _delay = delay;
        _ = Task.Run(SendLoop);
        // Проверка переподключения: RWMLWC_TEST_DROP_AFTER_S — один раз за запуск сервера оборвать это соединение
        // через столько секунд (как обрыв сети: без отказа и без уведомления).
        if (int.TryParse(Environment.GetEnvironmentVariable("RWMLWC_TEST_DROP_AFTER_S"), out int s) && s > 0
            && Interlocked.Exchange(ref _dropArmed, 1) == 0)
            _ = Task.Delay(TimeSpan.FromSeconds(s)).ContinueWith(_ => _inner.Close("проверка: обрыв связи"));
    }

    private static int _dropArmed;

    /// <summary>Задержка из RWMLWC_TEST_DELAY_MS; 0 — без задержки.</summary>
    /// <summary>Случайная добавка к задержке из RWMLWC_TEST_JITTER_MS (порядок сохраняется) — неровная доставка, как в интернете.</summary>
    public static int TestJitterMs => int.TryParse(Environment.GetEnvironmentVariable("RWMLWC_TEST_JITTER_MS"), out int ms) && ms > 0 ? ms : 0;

    private readonly Random _random = new();
    private DateTime _lastDue;
    private readonly object _gate = new();

    public static int TestDelayMs => int.TryParse(Environment.GetEnvironmentVariable("RWMLWC_TEST_DELAY_MS"), out int ms) && ms > 0 ? ms : 0;

    private async Task SendLoop()
    {
        try
        {
            // После каждого ожидания отправить всё, чему уже пора: Task.Delay на Windows спит не меньше ~15 мс,
            // и по одному сообщению за ожидание очередь росла бы без конца (сервер шлёт тики каждые 10 мс).
            ChannelReader<(DateTime due, Message message)> reader = _queue.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryPeek(out (DateTime due, Message message) head))
                {
                    TimeSpan wait = head.due - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait).ConfigureAwait(false);
                        continue;
                    }
                    reader.TryRead(out _);
                    _inner.Send(head.message);
                }
            }
        }
        catch (Exception)
        {
        }
    }

    public string Remote => _inner.Remote + " (+" + _delay.TotalMilliseconds.ToString("0") + " мс)";
    public bool IsOpen => _inner.IsOpen;
    public string? CloseReason => _inner.CloseReason;
    public Task Closed => _inner.Closed;
    public void Send(Message message)
    {
        lock (_gate)
        {
            DateTime due = DateTime.UtcNow + _delay;
            int jitter = TestJitterMs;
            if (jitter > 0) due += TimeSpan.FromMilliseconds(_random.Next(jitter + 1));
            if (due < _lastDue) due = _lastDue; // порядок сообщений не меняется: опоздавшее держит следующие
            _lastDue = due;
            _queue.Writer.TryWrite((due, message));
        }
    }
    public bool TryReceive(out Message message) => _inner.TryReceive(out message);
    public ValueTask<Message> ReceiveAsync(CancellationToken ct = default) => _inner.ReceiveAsync(ct);
    public void Close(string reason)
    {
        _queue.Writer.TryComplete();
        _inner.Close(reason);
    }
    public void SendPing() => _inner.SendPing();
    public int RoundTripMs => _inner.RoundTripMs;
    public ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        return _inner.DisposeAsync();
    }
}
