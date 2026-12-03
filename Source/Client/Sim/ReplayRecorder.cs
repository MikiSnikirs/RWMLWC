using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LudeonTK;
using RWMLWC.Shared;
using RWMLWC.Shared.Protocol;
using Verse;
using Message = RWMLWC.Shared.Protocol.Message;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Запись отрезка сессии для повтора (ReplayFile): с каждой загрузки общего снимка — заново. В игре стоит дёшево:
/// основа и так лежит в памяти (разница снимков), сообщения сервера маленькие. При расхождении отрезок сохраняется в
/// RWMLWC/replays/ (сжатие основы — в фоне); повтор у себя — ReplayPlayer (RWMLWC/replay.txt: replay=путь).
/// </summary>
internal static class ReplayRecorder
{
    private const int MaxMessages = 2_000_000;
    // 5 не хватало: при частых расхождениях (раз в минуту, 03.12) запись первого расхождения перезаписывалась
    // раньше, чем её разбирали. Файл ~5 МБ — 20 файлов ~100 МБ.
    private const int KeepFiles = 20;

    private static ReplayFile? current;
    private static byte[]? baseRaw;
    private static byte[]? lastPermissions, lastPlayers;
    private static bool saved;

    /// <summary>Последний сохранённый отрезок и его фоновая запись (для отчёта о расхождении — запись уходит другому игроку).</summary>
    public static string? LastSavedPath { get; private set; }
    public static System.Threading.Tasks.Task? LastSaveTask { get; private set; }

    public static string Dir => Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "replays");

    /// <summary>Начать отрезок: основа загружена, состояние клиента — как в этот момент.</summary>
    public static void Begin(ReplayFile header, byte[] raw, IEnumerable<CommandOrderedMessage> queue)
    {
        current = header;
        baseRaw = raw;
        saved = false;
        foreach (CommandOrderedMessage c in queue) header.InitialQueue.Add(ProtocolCodec.EncodeBody(c));
        // Права и состав, пришедшие до загрузки, — первыми: повтор начнёт с того же знания о них.
        if (lastPermissions != null) header.Messages.Add(lastPermissions);
        if (lastPlayers != null) header.Messages.Add(lastPlayers);
    }

    public static void Stop()
    {
        current = null;
        baseRaw = null;
    }

    public static void OnReceived(Message m)
    {
        if (ReplayPlayer.Active) return;
        bool keep = m is TickMessage || m is CommandOrderedMessage || m is PermissionsMessage || m is PlayersMessage;
        if (!keep) return;
        byte[] body = ProtocolCodec.EncodeBody(m);
        if (m is PermissionsMessage) lastPermissions = body;
        if (m is PlayersMessage) lastPlayers = body;
        ReplayFile? f = current;
        if (f == null) return;
        if (f.Messages.Count >= MaxMessages) { current = null; Log.Warning("[RWMLWC] запись повтора остановлена: слишком длинный отрезок"); return; }
        f.Messages.Add(body);
    }

    public static void OnOwnHash(MapHashMessage m)
    {
        if (ReplayPlayer.Active) return;
        current?.OwnHashes.Add(ProtocolCodec.EncodeBody(m));
    }

    /// <summary>Сохранить текущий отрезок (основа сжимается в фоне). Возвращает путь или null, если записи нет.</summary>
    public static string? Save(string note)
    {
        ReplayFile? f = current;
        byte[]? raw = baseRaw;
        if (f == null || raw == null || saved) return null;
        saved = true;
        var copy = new ReplayFile
        {
            PlayerId = f.PlayerId, SessionSeed = f.SessionSeed, BaseTick = f.BaseTick, BaseSnapshotId = f.BaseSnapshotId,
            TickUpTo = f.TickUpTo, StreamSpeed = f.StreamSpeed, SimSpeed = f.SimSpeed, Note = note,
            InitialQueue = f.InitialQueue.ToList(), Messages = f.Messages.ToList(), OwnHashes = f.OwnHashes.ToList(),
        };
        Directory.CreateDirectory(Dir);
        string path = Path.Combine(Dir, $"replay-{DateTime.UtcNow:yyyyMMdd-HHmmss}-p{f.PlayerId}-t{f.BaseTick}.rwr");
        LastSavedPath = path;
        LastSaveTask = Task.Run(() =>
        {
            try
            {
                copy.BasePacked = RWMLWC.Client.Maps.GameSnapshot.Pack(raw, 5);
                using (FileStream fs = File.Create(path)) copy.Write(fs);
                foreach (string old in Directory.GetFiles(Dir, "replay-*.rwr").OrderByDescending(File.GetLastWriteTimeUtc).Skip(KeepFiles))
                    File.Delete(old);
            }
            catch (Exception ex)
            {
                Log.Warning("[RWMLWC] повтор не сохранён: " + ex.Message);
            }
        });
        TestAutomation.Note($"replay: segment from tick {f.BaseTick} saved ({copy.Messages.Count} messages, {copy.OwnHashes.Count} hashes) to {path}");
        return path;
    }

    [DebugAction("RWMLWC", "Save replay of this segment", allowedGameStates = AllowedGameStates.Playing)]
    private static void SaveNow()
    {
        string? path = Save("сохранено вручную");
        Verse.Messages.Message(path != null ? "RWMLWC: повтор сохранён — " + path : "RWMLWC: записи повтора нет (ещё не было общего снимка)", RimWorld.MessageTypeDefOf.NeutralEvent, false);
    }
}
