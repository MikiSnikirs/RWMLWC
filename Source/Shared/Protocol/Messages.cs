using System;
using System.Collections.Generic;

namespace RWMLWC.Shared.Protocol;

/// <summary>
/// Тип сообщения — первые 2 байта кадра. Номера не переиспользуются:
/// удалённый тип оставляет дыру, новый получает следующий номер.
/// </summary>
public enum MessageType : ushort
{
    Hello = 1,
    Welcome = 2,
    Reject = 3,
    Command = 4,
    CommandOrdered = 5,
    Tick = 6,
    SpeedRequest = 7,
    SnapshotChunk = 8,
    MapHash = 9,
    MapClaim = 10,
    GrantPermission = 11,
    Permissions = 12,
    CommandRejected = 13,
    Notice = 14,
    SnapshotApplied = 15,
    Players = 16,
    Ping = 17,
    Pong = 18,
    Chat = 19,
    ChooseColor = 20,
    Cursor = 21,
    PlayerState = 22,
    Alarm = 23,
    TickAck = 24,
    /// <summary>Отметка точки на карте (v11): только интерфейс, в общий порядок не входит.</summary>
    MapPing = 25,
}

/// <summary>
/// Уровень прав игрока на карте (T-031). Владелец карты всегда <see cref="Full"/>.
/// Карта без владельца и уровень мира (<see cref="ProtocolIds.WorldMapId"/>) — <see cref="Full"/> для всех.
/// </summary>
public enum PermissionLevel : byte
{
    /// <summary>Нет доступа.</summary>
    None = 0,
    /// <summary>Видит карту, команд не отдаёт.</summary>
    Observer = 1,
    /// <summary>Строительство и разметка (дезигнаторы, чертежи, зоны).</summary>
    Build = 2,
    /// <summary>Всё, включая приказы пешкам.</summary>
    Full = 3,
}

/// <summary>Причина отказа сервера в подключении.</summary>
public enum RejectReason : byte
{
    Other = 0,
    ProtocolMismatch = 1,
    ModMismatch = 2,
    GameVersionMismatch = 3,
    ModListMismatch = 4,
    ServerFull = 5,
    NameTaken = 6,
    /// <summary>Пароль сервера не указан или неверен (v6).</summary>
    WrongPassword = 7,
    /// <summary>
    /// Выделенный сервер пуст и мира на нём нет: первый игрок должен прийти со своим миром (сейв или новая колония).
    /// Клиент предлагает создать или загрузить мир и подключается сам, когда игра начнётся.
    /// </summary>
    NoWorld = 8,
    /// <summary>
    /// Моды и порядок совпадают, а настройки модов отличаются от настроек хозяина сессии (v11). В отказе — файлы
    /// хозяина, которые у игрока другие; клиент предлагает записать их и перезапустить игру.
    /// </summary>
    ModConfigMismatch = 9,
    /// <summary>Версия сборки RWMLWC у игрока не та, что у хозяина сессии (v26): при одном протоколе игра всё равно идёт по-разному.</summary>
    ModVersionMismatch = 10,
}

/// <summary>Константы полей.</summary>
public static class ProtocolIds
{
    /// <summary><c>MapId</c> для команд и данных уровня мира, а не карты.</summary>
    public const int WorldMapId = -1;

    /// <summary>
    /// Вид команды «общий снимок мира» (вход без мира, лечение расхождения, общая перезагрузка).
    /// Клиент шлёт её с пустым <c>Payload</c>; сервер (v4) записывает в <c>Payload</c> рассылаемой
    /// <c>CommandOrdered</c> номер отдающего (<see cref="WorldSnapshotOrder"/>). Все с миром загружают снимок.
    /// </summary>
    public const int RequestWorldSnapshotKind = 100;

    /// <summary>
    /// Вид команды «сохранить мир на сервер» (v4, только от сервера, <c>PlayerId = 0</c>): отдающий из
    /// <c>Payload</c> снимает мир и шлёт куски с <c>SnapshotId = Seq &amp; 0x7FFFFFFF</c>; остальные её пропускают.
    /// </summary>
    public const int SaveWorldSnapshotKind = 101;

    /// <summary>
    /// Вид служебной команды «игрок в сети / не в сети» (v7, T-032): только от сервера, <c>PlayerId = 0</c>,
    /// <c>Payload</c> — <see cref="PlayerPresence"/>. Все клиенты применяют её на одном тике: это состояние игры
    /// (от него зависят режимы отсутствия, T-041/T-043).
    /// </summary>
    public const int PlayerPresenceKind = 102;

    /// <summary>
    /// Вид команды «раздать мой мир» (v19): игрок изменил игру вне симуляции так, что повторить это командой нельзя
    /// (редактор пешек Pawn Editor правит пешку напрямую). Клиент шлёт её с пустым <c>Payload</c>; сервер не рассылает
    /// её, а заказывает общий снимок (<see cref="RequestWorldSnapshotKind"/>) с отдающим — этим игроком.
    /// </summary>
    public const int ShareWorldKind = 103;

    /// <summary>
    /// <c>MapId</c> кусков <c>SnapshotChunk</c> с отчётом об ошибке (v8): клиент шлёт zip-архив отчёта кусками,
    /// сервер их не пересылает, а собирает и сохраняет в <c>bugreports/</c> рядом с копиями мира.
    /// </summary>
    public const int BugReportMapId = -3000;

    /// <summary>Номер «игрока» для команд и сообщений самого сервера.</summary>
    public const int ServerPlayerId = 0;
}

/// <summary>
/// <c>Payload</c> команд <see cref="ProtocolIds.RequestWorldSnapshotKind"/> и <see cref="ProtocolIds.SaveWorldSnapshotKind"/>
/// в <c>CommandOrdered</c> (v4): номер игрока, который отдаёт мир, int32. <see cref="ProtocolIds.ServerPlayerId"/> —
/// мир отдаёт сам сервер (своя копия). Пустой <c>Payload</c> — назначения нет (сервер v3).
/// </summary>
public static class WorldSnapshotOrder
{
    /// <param name="baseSnapshotId">v13: общий снимок, который применили все игроки с миром (0 — нет): отдающий может
    /// прислать разницу с ним вместо всего мира.</param>
    public static byte[] Encode(int senderPlayerId, int baseSnapshotId = 0)
    {
        var w = new PacketWriter();
        w.WriteInt32(senderPlayerId);
        w.WriteInt32(baseSnapshotId);
        return w.ToArray();
    }

    /// <summary>Номер общего снимка-основы для разницы; 0 — основы нет, нужен весь мир.</summary>
    public static int BaseSnapshotId(byte[]? payload)
    {
        if (payload == null || payload.Length < 8) return 0;
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4));
    }

    /// <summary>Номер отдающего или null, если назначения нет.</summary>
    public static int? Sender(byte[]? payload)
    {
        if (payload == null || payload.Length < 4) return null;
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload);
    }

    /// <summary>Номер снимка, который ждут клиенты для этой команды.</summary>
    public static int SnapshotId(long seq) => unchecked((int)(seq & 0x7FFFFFFF));
}

public abstract class Message
{
    public abstract MessageType Type { get; }
    public abstract void Write(PacketWriter w);
}

/// <summary>Клиент → сервер, первое сообщение после подключения.</summary>
public sealed class HelloMessage : Message
{
    public override MessageType Type => MessageType.Hello;

    /// <summary>Версия протокола клиента; сервер сверяет её с <see cref="ProtocolInfo.ProtocolVersion"/>.</summary>
    public int ProtocolVersion = ProtocolInfo.ProtocolVersion;
    public string ModId = ProtocolInfo.ModId;
    /// <summary>Версия игры, например «1.7.5005».</summary>
    public string GameVersion = "";
    public string PlayerName = "";
    /// <summary>Хеш списка модов и их версий. Как он считается — решает клиент; сервер только сравнивает.</summary>
    public ulong ModListHash;
    /// <summary>Мир локальной копии сейва у игрока (<c>WorldInfo.persistentRandomValue</c>); 0 — копии нет (T-044, v2).</summary>
    public ulong SaveWorldId;
    /// <summary>Игровой тик, на котором снята локальная копия сейва (T-044, v2); 0 — нет. Больше тик того же мира — новее копия.</summary>
    public int SaveTick;
    /// <summary>Пароль сервера (v6); пусто — без пароля.</summary>
    public string Password = "";
    /// <summary>
    /// Включённые моды в порядке загрузки (packageId в нижнем регистре). Необязательное поле в конце: сервер
    /// запоминает список сессии и при несовпадении отдаёт его в отказе, чтобы клиент мог поставить такой же.
    /// </summary>
    public List<string> ModIds = new();
    /// <summary>Настройки модов игрока (<see cref="ModConfigPack"/>, v11); пусто — не прислал.</summary>
    public byte[] ModConfigs = Array.Empty<byte>();
    /// <summary>Войти, даже если настройки модов отличаются от хозяйских (игрок выбрал «войти без обновления», v11).</summary>
    public bool AcceptConfigDiff;
    /// <summary>Версия сборки RWMLWC, например «0.0.26» (v26); пусто — не прислал.</summary>
    public string ModVersion = "";

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(ProtocolVersion);
        w.WriteString(ModId);
        w.WriteString(GameVersion);
        w.WriteString(PlayerName);
        w.WriteUInt64(ModListHash);
        w.WriteUInt64(SaveWorldId);
        w.WriteInt32(SaveTick);
        w.WriteString(Password);
        ModListCodec.Write(w, ModIds);
        w.WriteBytes(ModConfigs);
        w.WriteBool(AcceptConfigDiff);
        w.WriteString(ModVersion);
    }

    internal static HelloMessage Read(ref PacketReader r)
    {
        var msg = new HelloMessage
        {
            ProtocolVersion = r.ReadInt32(),
            ModId = r.ReadString(),
            GameVersion = r.ReadString(),
            PlayerName = r.ReadString(),
            ModListHash = r.ReadUInt64(),
            SaveWorldId = r.ReadUInt64(),
            SaveTick = r.ReadInt32(),
        };
        // Пароль — с v6. У старого клиента его нет: читаем, только если байты остались, чтобы сервер
        // ответил понятным отказом «другая версия протокола», а не разрывом из-за нехватки данных.
        if (r.Remaining > 0) msg.Password = r.ReadString();
        if (r.Remaining > 0) msg.ModIds = ModListCodec.Read(ref r);
        if (r.Remaining > 0) msg.ModConfigs = r.ReadBytes();
        if (r.Remaining > 0) msg.AcceptConfigDiff = r.ReadBool();
        if (r.Remaining > 0) msg.ModVersion = r.ReadString();
        return msg;
    }
}

/// <summary>Сервер → клиент: подключение принято.</summary>
public sealed class WelcomeMessage : Message
{
    public override MessageType Type => MessageType.Welcome;

    /// <summary>Номер игрока в сессии, выдаёт сервер.</summary>
    public int PlayerId;
    /// <summary>Тик общих часов на момент входа.</summary>
    public int ServerTick;
    /// <summary>Зерно сессии: от него клиент считает начальные состояния <c>Rand</c> карт (<c>PerMapSim.SessionSeed</c>).</summary>
    public uint SessionSeed;
    /// <summary>Мир, который хранит сервер; 0 — сервер ещё не получал сейв (T-044, v2).</summary>
    public ulong SaveWorldId;
    /// <summary>Тик последней копии сейва на сервере; 0 — нет (T-044, v2).</summary>
    public int SaveTick;

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(PlayerId);
        w.WriteInt32(ServerTick);
        w.WriteUInt32(SessionSeed);
        w.WriteUInt64(SaveWorldId);
        w.WriteInt32(SaveTick);
    }

    internal static WelcomeMessage Read(ref PacketReader r) => new()
    {
        PlayerId = r.ReadInt32(),
        ServerTick = r.ReadInt32(),
        SessionSeed = r.ReadUInt32(),
        SaveWorldId = r.ReadUInt64(),
        SaveTick = r.ReadInt32(),
    };
}

/// <summary>Сервер → клиент: подключение отклонено, после сообщения сервер закрывает соединение.</summary>
public sealed class RejectMessage : Message
{
    public override MessageType Type => MessageType.Reject;

    public RejectReason Reason;
    /// <summary>Текст для игрока.</summary>
    public string Detail = "";
    /// <summary>
    /// При <see cref="RejectReason.ModListMismatch"/> — список модов сессии в порядке загрузки (packageId в нижнем
    /// регистре); клиент предлагает поставить его и перезапустить игру. Необязательное поле в конце.
    /// </summary>
    public List<string> ModIds = new();
    /// <summary>При <see cref="RejectReason.ModConfigMismatch"/> — файлы настроек хозяина, которые у игрока другие (v11).</summary>
    public byte[] ModConfigs = Array.Empty<byte>();

    public override void Write(PacketWriter w)
    {
        w.WriteByte((byte)Reason);
        w.WriteString(Detail);
        ModListCodec.Write(w, ModIds);
        w.WriteBytes(ModConfigs);
    }

    internal static RejectMessage Read(ref PacketReader r)
    {
        var msg = new RejectMessage
        {
            Reason = (RejectReason)r.ReadByte(),
            Detail = r.ReadString(),
        };
        if (r.Remaining > 0) msg.ModIds = ModListCodec.Read(ref r);
        if (r.Remaining > 0) msg.ModConfigs = r.ReadBytes();
        return msg;
    }
}

/// <summary>Список модов в сообщениях: число и строки (с v11 пишется всегда, пустой — числом 0).</summary>
internal static class ModListCodec
{
    public const int MaxMods = 4096;

    public static void Write(PacketWriter w, List<string> ids)
    {
        w.WriteInt32(ids.Count);
        foreach (string id in ids) w.WriteString(id);
    }

    public static List<string> Read(ref PacketReader r)
    {
        int n = r.ReadCount(MaxMods, 4); // строка — минимум 4 байта длины
        var list = new List<string>(n);
        for (int i = 0; i < n; i++) list.Add(r.ReadString());
        return list;
    }
}

/// <summary>
/// Клиент → сервер: команда игрока. Сервер не разбирает <see cref="Payload"/>,
/// он назначает порядок и тик исполнения и рассылает <see cref="CommandOrderedMessage"/>.
/// </summary>
public sealed class CommandMessage : Message
{
    public override MessageType Type => MessageType.Command;

    /// <summary>Номер команды у этого клиента, растёт с 1. Нужен, чтобы клиент узнал свою команду в рассылке.</summary>
    public int ClientSeq;
    /// <summary>Карта (<c>Map.uniqueID</c>) или <see cref="ProtocolIds.WorldMapId"/>.</summary>
    public int MapId;
    /// <summary>Вид команды. Реестр видов ведёт клиент (зона A, T-020–T-023).</summary>
    public int Kind;
    /// <summary>
    /// Какой уровень прав нужен на карте <see cref="MapId"/>, чтобы сервер принял команду (T-031).
    /// Его ставит механизм перехвата ввода: разметка и чертежи — <see cref="PermissionLevel.Build"/>, остальное — <see cref="PermissionLevel.Full"/>.
    /// </summary>
    public PermissionLevel Required = PermissionLevel.Full;
    public byte[] Payload = Array.Empty<byte>();

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(ClientSeq);
        w.WriteInt32(MapId);
        w.WriteInt32(Kind);
        w.WriteByte((byte)Required);
        w.WriteBytes(Payload);
    }

    internal static CommandMessage Read(ref PacketReader r) => new()
    {
        ClientSeq = r.ReadInt32(),
        MapId = r.ReadInt32(),
        Kind = r.ReadInt32(),
        Required = ReadLevel(ref r),
        Payload = r.ReadBytes(),
    };

    internal static PermissionLevel ReadLevel(ref PacketReader r)
    {
        byte b = r.ReadByte();
        if (b > (byte)PermissionLevel.Full) throw new ProtocolException($"Неверный уровень прав: {b}");
        return (PermissionLevel)b;
    }
}

/// <summary>
/// Сервер → все клиенты: команда в общем порядке. Клиенты исполняют команды тика
/// <see cref="Tick"/> по возрастанию <see cref="Seq"/>.
/// </summary>
public sealed class CommandOrderedMessage : Message
{
    public override MessageType Type => MessageType.CommandOrdered;

    /// <summary>Глобальный номер команды в сессии, без пропусков.</summary>
    public long Seq;
    /// <summary>Тик, на котором команду исполняют все клиенты.</summary>
    public int Tick;
    public int PlayerId;
    public int ClientSeq;
    public int MapId;
    public int Kind;
    public byte[] Payload = Array.Empty<byte>();

    public override void Write(PacketWriter w)
    {
        w.WriteInt64(Seq);
        w.WriteInt32(Tick);
        w.WriteInt32(PlayerId);
        w.WriteInt32(ClientSeq);
        w.WriteInt32(MapId);
        w.WriteInt32(Kind);
        w.WriteBytes(Payload);
    }

    internal static CommandOrderedMessage Read(ref PacketReader r) => new()
    {
        Seq = r.ReadInt64(),
        Tick = r.ReadInt32(),
        PlayerId = r.ReadInt32(),
        ClientSeq = r.ReadInt32(),
        MapId = r.ReadInt32(),
        Kind = r.ReadInt32(),
        Payload = r.ReadBytes(),
    };
}

/// <summary>
/// Сервер → все клиенты: разрешение тикать. Клиент может исполнить тики до <see cref="TickUpTo"/> включительно;
/// все команды для этих тиков уже разосланы раньше этого сообщения.
/// </summary>
public sealed class TickMessage : Message
{
    public override MessageType Type => MessageType.Tick;

    public int TickUpTo;
    /// <summary>Общая скорость: 0 — пауза, 1..4 — как <c>TimeSpeed</c> игры.</summary>
    public byte Speed;

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(TickUpTo);
        w.WriteByte(Speed);
    }

    internal static TickMessage Read(ref PacketReader r) => new()
    {
        TickUpTo = r.ReadInt32(),
        Speed = r.ReadByte(),
    };
}

/// <summary>Клиент → сервер: скорость, которую выбрал игрок. Сервер применяет правило меньшей скорости.</summary>
public sealed class SpeedRequestMessage : Message
{
    public override MessageType Type => MessageType.SpeedRequest;

    /// <summary>0 — пауза, 1..4 — как <c>TimeSpeed</c> игры.</summary>
    public byte Speed;

    /// <summary>
    /// Игрок сам выбрал скорость или паузу (кнопки, клавиши) — v12: она ставится всем (кто последним выбрал, тот
    /// и задаёт). Ложь — служебная просьба: пауза на время окна (торговля), возврат после него, после загрузки мира;
    /// такая пауза остаётся своей у игрока, а возврат берёт общую выбранную скорость.
    /// </summary>
    public bool Explicit;

    public override void Write(PacketWriter w)
    {
        w.WriteByte(Speed);
        w.WriteBool(Explicit);
    }

    internal static SpeedRequestMessage Read(ref PacketReader r)
    {
        var m = new SpeedRequestMessage { Speed = r.ReadByte() };
        if (r.Remaining > 0) m.Explicit = r.ReadBool();
        return m;
    }
}

/// <summary>
/// Кусок снимка карты (в обе стороны: владелец → сервер → гость). Снимок режется на куски
/// по <see cref="ProtocolLimits.SnapshotChunkBytes"/>; формат и сжатие данных — T-030 (зона A).
/// </summary>
public sealed class SnapshotChunkMessage : Message
{
    public override MessageType Type => MessageType.SnapshotChunk;

    /// <summary>Номер снимка у отправителя; куски одного снимка имеют один номер.</summary>
    public int SnapshotId;
    public int MapId;
    /// <summary>Тик, на котором снят снимок.</summary>
    public int Tick;
    public int ChunkIndex;
    public int ChunkCount;
    public byte[] Data = Array.Empty<byte>();

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(SnapshotId);
        w.WriteInt32(MapId);
        w.WriteInt32(Tick);
        w.WriteInt32(ChunkIndex);
        w.WriteInt32(ChunkCount);
        w.WriteBytes(Data);
    }

    internal static SnapshotChunkMessage Read(ref PacketReader r)
    {
        var m = new SnapshotChunkMessage
        {
            SnapshotId = r.ReadInt32(),
            MapId = r.ReadInt32(),
            Tick = r.ReadInt32(),
            ChunkIndex = r.ReadInt32(),
            ChunkCount = r.ReadInt32(),
            Data = r.ReadBytes(),
        };
        if (m.ChunkCount < 1 || m.ChunkIndex < 0 || m.ChunkIndex >= m.ChunkCount)
            throw new ProtocolException($"Неверный номер куска снимка: {m.ChunkIndex} из {m.ChunkCount}");
        return m;
    }
}

/// <summary>Одна часть хеша карты (подсистема), например «things», «pawns», «rand».</summary>
public readonly record struct HashPart(string Name, ulong Value);

/// <summary>
/// Клиент → сервер: хеш состояния карты на тике. Сервер сравнивает хеши игроков по (MapId, Tick).
/// Части передаются по имени, чтобы новые подсистемы хеша (зона A, <c>MapStateHasher</c>) не меняли протокол.
/// </summary>
/// <summary>
/// Клиент → сервер (v9): «я дошёл до тика N». Чаще хешей (раз в 10 тиков): по нему сервер держит часы рядом с
/// самым медленным игроком (<c>SessionOptions.MaxLeadMs</c>).
/// </summary>
public sealed class TickAckMessage : Message
{
    public override MessageType Type => MessageType.TickAck;

    public int Tick;

    public override void Write(PacketWriter w) => w.WriteInt32(Tick);

    internal static TickAckMessage Read(ref PacketReader r) => new TickAckMessage { Tick = r.ReadInt32() };
}

public sealed class MapHashMessage : Message
{
    public override MessageType Type => MessageType.MapHash;

    public int MapId;
    public int Tick;
    public ulong Total;
    public List<HashPart> Parts = new();

    public override void Write(PacketWriter w)
    {
        if (Parts.Count > ProtocolLimits.MaxHashParts)
            throw new ProtocolException($"Частей хеша больше {ProtocolLimits.MaxHashParts}");
        w.WriteInt32(MapId);
        w.WriteInt32(Tick);
        w.WriteUInt64(Total);
        w.WriteInt32(Parts.Count);
        foreach (HashPart p in Parts)
        {
            w.WriteString(p.Name);
            w.WriteUInt64(p.Value);
        }
    }

    internal static MapHashMessage Read(ref PacketReader r)
    {
        var m = new MapHashMessage
        {
            MapId = r.ReadInt32(),
            Tick = r.ReadInt32(),
            Total = r.ReadUInt64(),
        };
        // Минимум на часть: 4 байта длины строки + 8 байт значения.
        int count = r.ReadCount(ProtocolLimits.MaxHashParts, 12);
        m.Parts = new List<HashPart>(count);
        for (int i = 0; i < count; i++)
            m.Parts.Add(new HashPart(r.ReadString(), r.ReadUInt64()));
        return m;
    }
}

/// <summary>Клиент → сервер: «эта карта моя» (основал поселение, хост своей колонии). Свободную карту сервер отдаёт заявителю.</summary>
public sealed class MapClaimMessage : Message
{
    public override MessageType Type => MessageType.MapClaim;

    public int MapId;

    public override void Write(PacketWriter w) => w.WriteInt32(MapId);

    internal static MapClaimMessage Read(ref PacketReader r) => new() { MapId = r.ReadInt32() };
}

/// <summary>Клиент → сервер: владелец карты выдаёт игроку уровень прав; <see cref="PermissionLevel.None"/> — отзыв.</summary>
public sealed class GrantPermissionMessage : Message
{
    public override MessageType Type => MessageType.GrantPermission;

    public int MapId;
    public int PlayerId;
    public PermissionLevel Level;
    /// <summary>
    /// «Управляющий» (v7, T-042): права действуют, только пока владелец не в сети, и снимаются,
    /// когда он вернётся.
    /// </summary>
    public bool UntilReturn;

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(MapId);
        w.WriteInt32(PlayerId);
        w.WriteByte((byte)Level);
        w.WriteBool(UntilReturn);
    }

    internal static GrantPermissionMessage Read(ref PacketReader r) => new()
    {
        MapId = r.ReadInt32(),
        PlayerId = r.ReadInt32(),
        Level = CommandMessage.ReadLevel(ref r),
        UntilReturn = r.ReadBool(),
    };
}

/// <summary>Выданные права на одной карте. <paramref name="UntilReturn"/> — «управляющий» (v7): только пока владельца нет.</summary>
public readonly record struct PermissionGrant(int PlayerId, PermissionLevel Level, bool UntilReturn = false);

/// <summary>Владелец и выданные права одной карты.</summary>
public sealed class MapPermissions
{
    public int MapId;
    public int OwnerPlayerId;
    public List<PermissionGrant> Grants = new();
}

/// <summary>Сервер → все: полная таблица владельцев и прав. Рассылается при входе игрока и при каждом изменении.</summary>
public sealed class PermissionsMessage : Message
{
    public override MessageType Type => MessageType.Permissions;

    public List<MapPermissions> Maps = new();

    public override void Write(PacketWriter w)
    {
        if (Maps.Count > ProtocolLimits.MaxMaps) throw new ProtocolException($"Карт больше {ProtocolLimits.MaxMaps}");
        w.WriteInt32(Maps.Count);
        foreach (MapPermissions m in Maps)
        {
            if (m.Grants.Count > ProtocolLimits.MaxGrantsPerMap) throw new ProtocolException($"Выданных прав больше {ProtocolLimits.MaxGrantsPerMap}");
            w.WriteInt32(m.MapId);
            w.WriteInt32(m.OwnerPlayerId);
            w.WriteInt32(m.Grants.Count);
            foreach (PermissionGrant g in m.Grants)
            {
                w.WriteInt32(g.PlayerId);
                w.WriteByte((byte)g.Level);
                w.WriteBool(g.UntilReturn);
            }
        }
    }

    internal static PermissionsMessage Read(ref PacketReader r)
    {
        var msg = new PermissionsMessage();
        int maps = r.ReadCount(ProtocolLimits.MaxMaps, 12);
        for (int i = 0; i < maps; i++)
        {
            var m = new MapPermissions { MapId = r.ReadInt32(), OwnerPlayerId = r.ReadInt32() };
            int grants = r.ReadCount(ProtocolLimits.MaxGrantsPerMap, 6);
            for (int j = 0; j < grants; j++)
                m.Grants.Add(new PermissionGrant(r.ReadInt32(), CommandMessage.ReadLevel(ref r), r.ReadBool()));
            msg.Maps.Add(m);
        }
        return msg;
    }
}

/// <summary>Сервер → автору: команда отклонена (нет прав) и никому не разослана.</summary>
public sealed class CommandRejectedMessage : Message
{
    public override MessageType Type => MessageType.CommandRejected;

    public int ClientSeq;
    public int MapId;
    public PermissionLevel Required;
    public PermissionLevel Had;

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(ClientSeq);
        w.WriteInt32(MapId);
        w.WriteByte((byte)Required);
        w.WriteByte((byte)Had);
    }

    internal static CommandRejectedMessage Read(ref PacketReader r) => new()
    {
        ClientSeq = r.ReadInt32(),
        MapId = r.ReadInt32(),
        Required = CommandMessage.ReadLevel(ref r),
        Had = CommandMessage.ReadLevel(ref r),
    };
}

/// <summary>Вид сообщения <see cref="NoticeMessage"/>.</summary>
public enum NoticeCode : ushort
{
    Info = 0,
    /// <summary>У игрока копия сейва новее, чем на сервере: сервер, вероятно, запущен со старой копии (T-044).</summary>
    NewerSaveOnClient = 1,
    /// <summary>У игрока копия другого мира.</summary>
    DifferentWorld = 2,
    /// <summary>
    /// Хеши карты у игроков разошлись (v3, для T-034). Текст: «карта M тик T: игрок X ≠ игрок Y».
    /// Сервер шлёт всем игрокам в сети, не чаще раза в <see cref="ProtocolLimits.DesyncNoticeIntervalTicks"/> тиков на карту.
    /// </summary>
    Desync = 3,
    /// <summary>Выбранный цвет уже занят другим игроком (v5); цвет игрока не изменился.</summary>
    ColorTaken = 4,
    /// <summary>
    /// Отдающий мир ушёл, не дослав снимок (v11): получатель этого сообщения отдаёт мир вместо него. Текст — номер
    /// снимка (SnapshotId); снимок снимается с мира в той же точке общего порядка (все ждущие стоят на ней).
    /// </summary>
    SnapshotTakeOver = 5,
    /// <summary>Сервер отключает игрока (команда kick): клиент не переподключается сам. Старые клиенты покажут текст.</summary>
    Kicked = 6,
}

/// <summary>Сервер → клиенту: предупреждение или сведение для показа игроку; соединение не рвёт.</summary>
public sealed class NoticeMessage : Message
{
    public override MessageType Type => MessageType.Notice;

    public NoticeCode Code;
    public string Text = "";

    public override void Write(PacketWriter w)
    {
        w.WriteUInt16((ushort)Code);
        w.WriteString(Text);
    }

    internal static NoticeMessage Read(ref PacketReader r) => new()
    {
        Code = (NoticeCode)r.ReadUInt16(),
        Text = r.ReadString(),
    };
}

/// <summary>
/// Клиент → сервер: снимок загружен, клиент готов тикать с <see cref="Tick"/>. Сервер возобновляет тики,
/// когда подтвердили все, кто загружает снимок (правило «загружают все», запись A 15:10; поток — T-032/T-034/T-045).
/// </summary>
public sealed class SnapshotAppliedMessage : Message
{
    public override MessageType Type => MessageType.SnapshotApplied;

    public int SnapshotId;
    public int Tick;

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(SnapshotId);
        w.WriteInt32(Tick);
    }

    internal static SnapshotAppliedMessage Read(ref PacketReader r) => new()
    {
        SnapshotId = r.ReadInt32(),
        Tick = r.ReadInt32(),
    };
}

/// <summary>Игрок сессии в сообщении <see cref="PlayersMessage"/>.</summary>
/// <summary>
/// <paramref name="PingMs"/> — время туда-обратно до сервера в мс; -1 — ещё не измерено или игрок не в сети.
/// <paramref name="Color"/> — цвет игрока 0xRRGGBB (v5); 0 — ещё не выбран.
/// <paramref name="Idle"/> — игрок в сети, но отошёл (v6): его скорость не учитывается.
/// </summary>
/// <param name="BehindMs">v13: насколько игрок отстаёт от часов сервера, мс игры (-1 — неизвестно, не в сети или без мира).</param>
/// <param name="HoldsClock">v13: часы сервера сейчас ждут этого игрока (он самый медленный и упёрся в max_lead).</param>
public readonly record struct PlayerInfo(int PlayerId, string Name, bool Online, int PingMs, int Color = PlayerColors.None, bool Idle = false,
    int BehindMs = -1, bool HoldsClock = false);

/// <summary>
/// Сервер → клиентам: состав сессии (v3). Все игроки, которые когда-либо входили, по возрастанию номера:
/// ушедший остаётся в списке с <c>Online = false</c> (его номер и права сохраняются до его возвращения).
/// Рассылается всем в сети при входе, возврате и уходе любого игрока (новый игрок получает его сразу после <c>Welcome</c>),
/// а также раз в <see cref="ProtocolLimits.PlayersRefreshMs"/> мс, если изменился пинг.
/// </summary>
public sealed class PlayersMessage : Message
{
    public override MessageType Type => MessageType.Players;

    public List<PlayerInfo> Players = new();

    public override void Write(PacketWriter w)
    {
        if (Players.Count > ProtocolLimits.MaxPlayersInList) throw new ProtocolException($"Игроков больше {ProtocolLimits.MaxPlayersInList}");
        w.WriteInt32(Players.Count);
        foreach (PlayerInfo p in Players)
        {
            w.WriteInt32(p.PlayerId);
            w.WriteString(p.Name);
            w.WriteBool(p.Online);
            w.WriteInt32(p.PingMs);
            w.WriteInt32(p.Color);
            w.WriteBool(p.Idle);
            w.WriteInt32(p.BehindMs);
            w.WriteBool(p.HoldsClock);
        }
    }

    internal static PlayersMessage Read(ref PacketReader r)
    {
        var msg = new PlayersMessage();
        int n = r.ReadCount(ProtocolLimits.MaxPlayersInList, 23);
        for (int i = 0; i < n; i++)
            msg.Players.Add(new PlayerInfo(r.ReadInt32(), r.ReadString(), r.ReadBool(), r.ReadInt32(), r.ReadInt32(), r.ReadBool(), r.ReadInt32(), r.ReadBool()));
        return msg;
    }
}

/// <summary>
/// Проверка связи (v3), в обе стороны. Отвечает сам транспорт (<c>ConnectionBase</c>): получатель сразу шлёт
/// <see cref="PongMessage"/> с тем же <see cref="Timestamp"/>, приложению ни то ни другое не передаётся.
/// <see cref="Timestamp"/> — отметка часов отправителя, получатель её не толкует.
/// </summary>
public sealed class PingMessage : Message
{
    public override MessageType Type => MessageType.Ping;

    public ulong Timestamp;

    public override void Write(PacketWriter w) => w.WriteUInt64(Timestamp);

    internal static PingMessage Read(ref PacketReader r) => new() { Timestamp = r.ReadUInt64() };
}

/// <summary>Ответ на <see cref="PingMessage"/> (v3).</summary>
public sealed class PongMessage : Message
{
    public override MessageType Type => MessageType.Pong;

    public ulong Timestamp;

    public override void Write(PacketWriter w) => w.WriteUInt64(Timestamp);

    internal static PongMessage Read(ref PacketReader r) => new() { Timestamp = r.ReadUInt64() };
}

/// <summary>
/// Чат (v3). Клиент → сервер: <see cref="PlayerId"/> не читается (сервер ставит номер автора сам).
/// Сервер → все в сети, включая автора: номер автора и текст. Текст не длиннее <see cref="ProtocolLimits.MaxChatChars"/> символов.
/// </summary>
public sealed class ChatMessage : Message
{
    public override MessageType Type => MessageType.Chat;

    public int PlayerId;
    public string Text = "";

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(PlayerId);
        w.WriteString(Text);
    }

    internal static ChatMessage Read(ref PacketReader r) => new() { PlayerId = r.ReadInt32(), Text = r.ReadString() };
}

/// <summary>Цвета игроков (v5).</summary>
public static class PlayerColors
{
    /// <summary>Цвет не выбран: клиент рисует серым.</summary>
    public const int None = 0;

    /// <summary>Допустимый цвет: 0xRRGGBB, не <see cref="None"/>.</summary>
    public static bool IsValid(int color) => color > 0 && color <= 0xFFFFFF;
}

/// <summary>Клиент → сервер (v5): выбрать свой цвет 0xRRGGBB (палитра — у клиента). Ответ — новый <c>Players</c> или <c>Notice ColorTaken</c>.</summary>
public sealed class ChooseColorMessage : Message
{
    public override MessageType Type => MessageType.ChooseColor;

    public int Color;

    public override void Write(PacketWriter w) => w.WriteInt32(Color);

    internal static ChooseColorMessage Read(ref PacketReader r) => new() { Color = r.ReadInt32() };
}

/// <summary>
/// Курсор игрока (v5): клиент → сервер → остальные. В общий порядок команд не входит, на симуляцию не влияет.
/// <see cref="PlayerId"/> от клиента не читается (ставит сервер). <see cref="MapId"/> = <see cref="NoCursor"/> — курсора нет
/// (игрок не смотрит на карту). X, Z — точка на карте в клетках. От игрока не чаще <see cref="ProtocolLimits.MaxCursorsPerSecond"/> в секунду.
/// </summary>
public sealed class CursorMessage : Message
{
    public const int NoCursor = -2;

    public override MessageType Type => MessageType.Cursor;

    public int PlayerId;
    public int MapId;
    public float X;
    public float Z;

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(PlayerId);
        w.WriteInt32(MapId);
        w.WriteInt32(BitConverter.SingleToInt32Bits(X));
        w.WriteInt32(BitConverter.SingleToInt32Bits(Z));
    }

    internal static CursorMessage Read(ref PacketReader r) => new()
    {
        PlayerId = r.ReadInt32(),
        MapId = r.ReadInt32(),
        X = BitConverter.Int32BitsToSingle(r.ReadInt32()),
        Z = BitConverter.Int32BitsToSingle(r.ReadInt32()),
    };
}

/// <summary>
/// Отметка точки на карте (v11): клиент → сервер (PlayerId не важен), сервер → всем остальным в сети с номером
/// отметившего. Только интерфейс — кольцо в цвете игрока и сообщение со ссылкой на точку.
/// </summary>
public sealed class MapPingMessage : Message
{
    public override MessageType Type => MessageType.MapPing;

    public int PlayerId;
    public int MapId;
    public float X;
    public float Z;

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(PlayerId);
        w.WriteInt32(MapId);
        w.WriteInt32(BitConverter.SingleToInt32Bits(X));
        w.WriteInt32(BitConverter.SingleToInt32Bits(Z));
    }

    internal static MapPingMessage Read(ref PacketReader r) => new()
    {
        PlayerId = r.ReadInt32(),
        MapId = r.ReadInt32(),
        X = BitConverter.Int32BitsToSingle(r.ReadInt32()),
        Z = BitConverter.Int32BitsToSingle(r.ReadInt32()),
    };
}

/// <summary>
/// Клиент → сервер (v6, T-040): игрок отошёл или вернулся. Отошедший — нет ввода дольше заданного клиентом времени;
/// его выбор скорости сервер не учитывает (если отошли все — учитывает всех).
/// </summary>
public sealed class PlayerStateMessage : Message
{
    public override MessageType Type => MessageType.PlayerState;

    public bool Idle;

    /// <summary>
    /// v23: игрок занят своей долгой операцией вне симуляции (перестройка слоёв карты мира): тикать не может, часы его
    /// не ждут — потом он догоняет. Жалоба 03.12: «открыл карту мира — у второго игрока пауза».
    /// </summary>
    public bool Busy;

    public override void Write(PacketWriter w)
    {
        w.WriteBool(Idle);
        w.WriteBool(Busy);
    }

    internal static PlayerStateMessage Read(ref PacketReader r) => new() { Idle = r.ReadBool(), Busy = r.ReadBool() };
}

/// <summary>
/// Тревога (v6, T-040). Клиент → сервер: на карте <see cref="MapId"/> крупная угроза (<see cref="Text"/> — заголовок письма).
/// Сервер решает: если хозяин карты отошёл (или карта без хозяина и кто-то отошёл), ставит общую паузу на
/// <see cref="Seconds"/> и рассылает тревогу всем (сервер → все: <see cref="PlayerId"/> — хозяин карты, кого зовут).
/// Пауза снимается раньше, когда тот вернулся. Повтор по той же карте — не чаще раза в <see cref="ProtocolLimits.AlarmRepeatSeconds"/>.
/// </summary>
public sealed class AlarmMessage : Message
{
    public override MessageType Type => MessageType.Alarm;

    public int MapId;
    public int PlayerId;
    public int Seconds;
    public string Text = "";

    public override void Write(PacketWriter w)
    {
        w.WriteInt32(MapId);
        w.WriteInt32(PlayerId);
        w.WriteInt32(Seconds);
        w.WriteString(Text);
    }

    internal static AlarmMessage Read(ref PacketReader r) => new()
    {
        MapId = r.ReadInt32(),
        PlayerId = r.ReadInt32(),
        Seconds = r.ReadInt32(),
        Text = r.ReadString(),
    };
}

/// <summary><c>Payload</c> команды <see cref="ProtocolIds.PlayerPresenceKind"/> (v7): номер игрока (int32) и «в сети» (bool).</summary>
public static class PlayerPresence
{
    public static byte[] Encode(int playerId, bool online)
    {
        var w = new PacketWriter();
        w.WriteInt32(playerId);
        w.WriteBool(online);
        return w.ToArray();
    }

    public static (int playerId, bool online)? Decode(byte[]? payload)
    {
        if (payload == null || payload.Length < 5) return null;
        var r = new PacketReader(payload);
        return (r.ReadInt32(), r.ReadBool());
    }
}
