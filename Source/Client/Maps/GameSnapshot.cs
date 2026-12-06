using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using Verse;

namespace RWMLWC.Client.Maps;

/// <summary>
/// Снимок состояния игры для передачи другому клиенту (T-030, первый этап).
///
/// Первый этап — снимок ВСЕЙ игры штатными средствами: игра сама сохраняет себя в файл и сама
/// загружает из файла, мы только сжимаем и разжимаем байты. Никакой рефлексии и своих путей
/// загрузки: это тот же код, которым игра грузит сейвы, поэтому он работает с любыми модами.
///
/// Цена: размер и время загрузки как у обычного сейва. Снимок одной карты в идущую игру
/// (без перезагрузки мира) — второй этап, см. docs/research/io.md, раздел 1.
///
/// Вызывать только между тиками (не внутри DoSingleTick): тогда Rand симуляции убран
/// в MapRandContext, и ни сохранение, ни загрузка его не сдвигают.
/// </summary>
public static class GameSnapshot
{
    /// <summary>Имена временных сейвов в папке сохранений игры.</summary>
    public const string OutName = "RWMLWC-snapshot-out";
    public const string InName = "RWMLWC-snapshot-in";

    /// <summary>Автосохранения сессии в папке сохранений: «RWMLWC-автосохранение-1» … «-N», по кругу.</summary>
    public const string AutosavePrefix = "RWMLWC-автосохранение-";

    /// <summary>
    /// Автосохранение у отдающего мир: обычный сейв в папку сохранений (загружается кнопкой «Загрузить»).
    /// raw == null — только что снятый снимок (файл OutName), иначе — собранный мир (раздельный счёт колоний).
    /// Пишется в самый старый из N слотов (N — из настроек мода). Ошибка записи сессию не трогает.
    /// </summary>
    public static void KeepAutosave(byte[]? raw = null)
    {
        try
        {
            int keep = Math.Clamp(RwmlwcMod.Settings?.AutosaveKeep ?? 5, 1, 20);
            string? pick = null;
            DateTime oldest = DateTime.MaxValue;
            for (int i = 1; i <= keep; i++)
            {
                string p = GenFilePaths.FilePathForSavedGame(AutosavePrefix + i);
                if (!File.Exists(p))
                {
                    pick = p;
                    break;
                }
                DateTime t = File.GetLastWriteTimeUtc(p);
                if (t < oldest)
                {
                    oldest = t;
                    pick = p;
                }
            }
            if (raw != null) File.WriteAllBytes(pick!, raw);
            else File.Copy(GenFilePaths.FilePathForSavedGame(OutName), pick!, true);
            Sim.TestAutomation.Note("autosave: local copy " + Path.GetFileName(pick));
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] автосохранение в папку сохранений не записано: " + ex.Message);
        }
    }

    public struct Stats
    {
        public int rawBytes;
        public int packedBytes;
        public long saveMs;
        public long packMs;

        public override string ToString() =>
            $"raw={rawBytes} bytes, packed={packedBytes} bytes ({(rawBytes > 0 ? 100.0 * packedBytes / rawBytes : 0):F1}%), save={saveMs} ms, pack={packMs} ms";
    }

    /// <summary>Снять снимок текущей игры без сжатия (сжатие — отдельно, можно в фоне).</summary>
    public static byte[] TakeRaw(out Stats stats)
    {
        stats = default;
        Stopwatch sw = Stopwatch.StartNew();
        Sim.TestAutomation.Note("snapshot: SaveGame start (" + OutName + ")");
        GameDataSaveLoader.SaveGame(OutName);
        Sim.TestAutomation.Note("snapshot: SaveGame done in " + sw.ElapsedMilliseconds + " ms");
        stats.saveMs = sw.ElapsedMilliseconds;
        byte[] raw = File.ReadAllBytes(GenFilePaths.FilePathForSavedGame(OutName));
        stats.rawBytes = raw.Length;
        return raw;
    }

    /// <summary>Загрузить игру из несжатого снимка (см. <see cref="Apply"/>).</summary>
    public static void ApplyRaw(byte[] raw)
    {
        File.WriteAllBytes(GenFilePaths.FilePathForSavedGame(InName), raw);
        GameDataSaveLoader.LoadGame(InName);
    }

    /// <summary>Снять снимок текущей игры. Возвращает сжатые байты.</summary>
    public static byte[] Take(out Stats stats)
    {
        stats = default;
        Stopwatch sw = Stopwatch.StartNew();
        Sim.TestAutomation.Note("snapshot: SaveGame start (" + OutName + ")");
        GameDataSaveLoader.SaveGame(OutName);
        Sim.TestAutomation.Note("snapshot: SaveGame done in " + sw.ElapsedMilliseconds + " ms");
        stats.saveMs = sw.ElapsedMilliseconds;

        byte[] raw = File.ReadAllBytes(GenFilePaths.FilePathForSavedGame(OutName));
        stats.rawBytes = raw.Length;

        sw.Restart();
        byte[] packed = Pack(raw);
        stats.packMs = sw.ElapsedMilliseconds;
        stats.packedBytes = packed.Length;
        return packed;
    }

    /// <summary>
    /// Загрузить игру из снимка. Текущая игра уничтожается сразу, загрузка идёт штатным
    /// экраном загрузки. Нельзя вызывать изнутри тика.
    /// </summary>
    public static void Apply(byte[] packed)
    {
        byte[] raw = Unpack(packed);
        File.WriteAllBytes(GenFilePaths.FilePathForSavedGame(InName), raw);
        GameDataSaveLoader.LoadGame(InName);
    }

    public static byte[] Pack(byte[] raw)
    {
        using MemoryStream output = new MemoryStream(raw.Length / 8 + 1024);
        using (BrotliStream brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            brotli.Write(raw, 0, raw.Length);
        }
        return output.ToArray();
    }

    /// <summary>
    /// Сжать с уровнем Brotli 0–11. Замер на мире сборки (38 МиБ): 1 — 6,33 МиБ за 46 мс; 5 — 5,58 МиБ за 361 мс;
    /// 9 — 5,45 МиБ за 2,5 с. Распаковка любого — ~45 мс. Для фона берём 5.
    /// </summary>
    public static byte[] Pack(byte[] raw, int quality)
    {
        using var encoder = new BrotliEncoder(quality, 22);
        byte[] dst = new byte[BrotliEncoder.GetMaxCompressedLength(raw.Length)];
        if (encoder.Compress(raw, dst, out _, out int written, isFinalBlock: true) != System.Buffers.OperationStatus.Done) return Pack(raw);
        byte[] result = new byte[written];
        Buffer.BlockCopy(dst, 0, result, 0, written);
        return result;
    }

    public static byte[] Unpack(byte[] packed)
    {
        using MemoryStream input = new MemoryStream(packed);
        using BrotliStream brotli = new BrotliStream(input, CompressionMode.Decompress);
        using MemoryStream output = new MemoryStream(packed.Length * 8);
        brotli.CopyTo(output);
        return output.ToArray();
    }
}
