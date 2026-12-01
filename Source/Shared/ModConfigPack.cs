using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using RWMLWC.Shared.Protocol;

namespace RWMLWC.Shared;

/// <summary>
/// Настройки модов (файлы Config/Mod_*.xml) в сообщениях: имя файла и содержимое; <c>null</c> — файла нет (мод на
/// настройках по умолчанию). Упаковка — deflate. Хозяин настроек сессии — игрок, задавший список модов; при входе
/// сервер сравнивает настройки входящего с хозяйскими и при разнице отказывает, прислав нужные файлы.
/// </summary>
public static class ModConfigPack
{
    public const int MaxFiles = 4000;
    public const int MaxFileBytes = 2 * 1024 * 1024;

    public static byte[] Pack(IReadOnlyList<(string name, byte[]? content)> files)
    {
        if (files.Count == 0) return Array.Empty<byte>();
        var w = new PacketWriter(16 * 1024);
        w.WriteInt32(files.Count);
        foreach ((string name, byte[]? content) in files)
        {
            w.WriteString(name);
            w.WriteBool(content != null);
            if (content != null) w.WriteBytes(content);
        }
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Optimal, true))
        {
            byte[] raw = w.ToArray();
            z.Write(raw, 0, raw.Length);
        }
        return ms.ToArray();
    }

    public static List<(string name, byte[]? content)> Unpack(byte[] packed)
    {
        var files = new List<(string, byte[]?)>();
        if (packed.Length == 0) return files;
        using var raw = new MemoryStream();
        using (var z = new DeflateStream(new MemoryStream(packed), CompressionMode.Decompress))
        {
            // Не больше предела блока протокола: «бомба» deflate не раздует память сервера.
            byte[] buf = new byte[81920];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                raw.Write(buf, 0, n);
                if (raw.Length > 64L * 1024 * 1024) throw new ProtocolException("настройки модов: распакованные данные слишком велики");
            }
        }
        var r = new PacketReader(raw.ToArray());
        int count = r.ReadCount(MaxFiles, 5);
        for (int i = 0; i < count; i++)
        {
            string name = r.ReadString();
            bool exists = r.ReadBool();
            files.Add((name, exists ? r.ReadBytes() : null));
        }
        return files;
    }

    /// <summary>
    /// Чем настройки игрока отличаются от хозяйских: файлы хозяина (с содержимым или «нет файла»), которые у игрока
    /// другие. Сравниваются только имена, которые есть у обоих (имя файла содержит папку мода, а она у копий из
    /// Мастерской и из папки Mods разная — такие файлы сопоставить нельзя).
    /// </summary>
    public static List<(string name, byte[]? content)> Diff(IReadOnlyList<(string name, byte[]? content)> owner,
        IReadOnlyList<(string name, byte[]? content)> player)
    {
        var mine = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, byte[]? content) in player) mine[name] = content;
        var diff = new List<(string, byte[]?)>();
        foreach ((string name, byte[]? content) in owner)
        {
            if (!mine.TryGetValue(name, out byte[]? theirs)) continue;
            bool same = content == null ? theirs == null : theirs != null && content.AsSpan().SequenceEqual(theirs);
            if (!same) diff.Add((name, content));
        }
        return diff;
    }
}
