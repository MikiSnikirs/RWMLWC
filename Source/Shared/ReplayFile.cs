using System;
using System.Collections.Generic;
using System.IO;

namespace RWMLWC.Shared;

/// <summary>
/// Запись отрезка сессии для повтора у себя (как commands.log + сейв в OpenTTD): общий снимок-основа, состояние
/// клиента в момент его загрузки (очередь команд, разрешённый тик, скорость), все сообщения сервера, влияющие на игру,
/// и свои хеши проверок. Повтор (ReplayPlayer в клиенте) загружает основу и прогоняет сообщения тем же кодом, что в игре.
/// Тела сообщений — ProtocolCodec.EncodeBody.
/// </summary>
public sealed class ReplayFile
{
    private const uint Magic = 0x50525752; // "RWRP"
    public const int CurrentVersion = 1;

    public int Version = CurrentVersion;
    public int ProtocolVersion = ProtocolInfo.ProtocolVersion;
    public int PlayerId;
    public uint SessionSeed;
    public int BaseTick;
    public int BaseSnapshotId;
    public int TickUpTo;
    public byte StreamSpeed;
    public byte SimSpeed;
    public string Note = "";
    /// <summary>Основа: сейв, сжатый Brotli (как GameSnapshot.Pack).</summary>
    public byte[] BasePacked = Array.Empty<byte>();
    /// <summary>Очередь команд клиента в момент загрузки основы (уже пришедшие, ещё не исполненные).</summary>
    public List<byte[]> InitialQueue = new();
    /// <summary>Сообщения сервера после загрузки основы, в порядке прихода.</summary>
    public List<byte[]> Messages = new();
    /// <summary>Свои хеши проверок (MapHash), в порядке отправки.</summary>
    public List<byte[]> OwnHashes = new();

    public void Write(Stream s)
    {
        var w = new BinaryWriter(s);
        w.Write(Magic);
        w.Write(Version);
        w.Write(ProtocolVersion);
        w.Write(PlayerId);
        w.Write(SessionSeed);
        w.Write(BaseTick);
        w.Write(BaseSnapshotId);
        w.Write(TickUpTo);
        w.Write(StreamSpeed);
        w.Write(SimSpeed);
        w.Write(Note);
        w.Write(BasePacked.Length);
        w.Write(BasePacked);
        WriteList(w, InitialQueue);
        WriteList(w, Messages);
        WriteList(w, OwnHashes);
        w.Flush();
    }

    public static ReplayFile Read(Stream s)
    {
        var r = new BinaryReader(s);
        if (r.ReadUInt32() != Magic) throw new InvalidDataException("не файл повтора RWMLWC");
        var f = new ReplayFile { Version = r.ReadInt32() };
        if (f.Version != CurrentVersion) throw new InvalidDataException("версия файла повтора " + f.Version + ", ожидается " + CurrentVersion);
        f.ProtocolVersion = r.ReadInt32();
        f.PlayerId = r.ReadInt32();
        f.SessionSeed = r.ReadUInt32();
        f.BaseTick = r.ReadInt32();
        f.BaseSnapshotId = r.ReadInt32();
        f.TickUpTo = r.ReadInt32();
        f.StreamSpeed = r.ReadByte();
        f.SimSpeed = r.ReadByte();
        f.Note = r.ReadString();
        f.BasePacked = r.ReadBytes(r.ReadInt32());
        f.InitialQueue = ReadList(r);
        f.Messages = ReadList(r);
        f.OwnHashes = ReadList(r);
        return f;
    }

    private static void WriteList(BinaryWriter w, List<byte[]> list)
    {
        w.Write(list.Count);
        foreach (byte[] b in list) { w.Write(b.Length); w.Write(b); }
    }

    private static List<byte[]> ReadList(BinaryReader r)
    {
        int n = r.ReadInt32();
        if (n < 0 || n > 50_000_000) throw new InvalidDataException("неверное число записей: " + n);
        var list = new List<byte[]>(n);
        for (int i = 0; i < n; i++) list.Add(r.ReadBytes(r.ReadInt32()));
        return list;
    }
}
