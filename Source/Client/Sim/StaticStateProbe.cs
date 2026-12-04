using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Снимок статических полей игры и модов для отчёта о расхождении (statics.txt) и их сравнение у двух игроков.
/// Класс причин, найденный 04.12: статическое поле, которое не сохраняется в мир и у давно играющего и только что
/// вошедшего разное (ListerHaulables.groupCycleIndex, кэш бунта рабов, MapGenerator.playerStartSpotInt). Вместо
/// часов прогонов — список полей, которые у двух игроков различаются.
/// Значение поля — коротко: числа и строки как есть, коллекции — число элементов, вещи/описания/карты — номер или
/// имя, прочие объекты — тип. Чтение поля запускает статический конструктор типа, если он ещё не выполнялся:
/// снимок делается только при расхождении — сразу за ним общая перезагрузка мира; исключения при чтении глотаются.
/// </summary>
internal static class StaticStateProbe
{
    private static readonly string[] SkipAssemblyPrefixes =
    {
        "System", "Microsoft", "mscorlib", "netstandard", "Unity", "UnityEngine", "Waylith", "Brutal", "Mono.", "0Harmony",
        "HarmonyLib", "MonoMod", "Newtonsoft", "NAudio", "K4os", "ZstdSharp", "AssetsTools", "Fmod5Sharp", "ISharpZipLib",
        "CommunityToolkit", "IndexRange", "OggVorbisEncoder", "PsdSharp", "VulkanEx", "AssetRipper", "JxlSharp", "steamworks",
        "com.rlabrecque", "Steamworks", "SharpZipLib", "ICSharpCode", "Ionic", "YamlDotNet", "SixLabors",
        "RWMLWC", "HarmonySharedState", // свои поля (у игроков разные по устройству: имя, папка, сеть) и общий реестр Harmony
    };

    // Поля чисто интерфейса: окна, текстуры, звук — у игроков разные и для симуляции не важны.
    private static readonly string[] SkipTypeWords =
    {
        "Window", "Dialog", "Widget", "Texture", "Material", "Graphic", "Sound", "Music", "Camera", "Tab", "Gizmo",
        "Readout", "Tooltip", "Draw", "Render", "UI", "Mesh", "Shader", "Font", "Menu", "Screen", "Icon", "Overlay",
    };

    public static string Dump()
    {
        var sb = new StringBuilder(1 << 20);
        sb.AppendLine("# RWMLWC statics v1; assembly|type.field=value");
        int fields = 0;
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            string an = asm.GetName().Name ?? "";
            if (asm.IsDynamic || SkipAssemblyPrefixes.Any(p => an.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
            catch { continue; }
            foreach (Type t in types.OrderBy(x => x.FullName, StringComparer.Ordinal))
            {
                if (t == null || t.ContainsGenericParameters || t.FullName == null || t.FullName.Contains('<')) continue;
                if (SkipTypeWords.Any(w => t.Name.Contains(w))) continue;
                FieldInfo[] fs;
                try { fs = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
                catch { continue; }
                foreach (FieldInfo f in fs)
                {
                    if (f.IsLiteral || f.Name.Contains('<') || typeof(Delegate).IsAssignableFrom(f.FieldType)) continue;
                    string v;
                    try { v = Format(f.GetValue(null)); }
                    catch { continue; }
                    sb.Append(an).Append('|').Append(t.FullName).Append('.').Append(f.Name).Append('=').Append(v).Append('\n');
                    fields++;
                }
            }
        }
        sb.Append("# fields ").Append(fields).Append('\n');
        return sb.ToString();
    }

    private static string Format(object? o)
    {
        switch (o)
        {
            case null: return "null";
            case string s: return s.Length > 60 ? "str#" + s.Length + ":" + s.GetHashCode().ToString("X8", CultureInfo.InvariantCulture) : "\"" + s.Replace("\n", " ") + "\"";
            case float f: return f.ToString("R", CultureInfo.InvariantCulture);
            case double d: return d.ToString("R", CultureInfo.InvariantCulture);
            case IFormattable fm when o.GetType().IsPrimitive || o is Enum || o is decimal: return fm.ToString(null, CultureInfo.InvariantCulture);
            case bool b: return b ? "true" : "false";
            case Thing th: return "Thing#" + th.thingIDNumber;
            case Def def: return "Def:" + def.defName;
            case Map m: return "Map#" + m.uniqueID;
            case IntVec3 c: return c.ToString();
            case ICollection col: return o.GetType().Name + "[" + col.Count + "]";
        }
        Type tp = o.GetType();
        if (tp.IsValueType)
        {
            string s = o.ToString() ?? "";
            return s.Length > 80 ? tp.Name + "#" + s.GetHashCode().ToString("X8", CultureInfo.InvariantCulture) : s;
        }
        return "obj:" + tp.Name;
    }

    /// <summary>Поля с разными значениями в двух снимках (без шума: время, кадры, счётчики интерфейса — по словам в имени).</summary>
    public static List<string> Diff(string mine, string other, int max = 40)
    {
        Dictionary<string, string> Parse(string text)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in text.Split('\n'))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq > 0) d[line.Substring(0, eq)] = line.Substring(eq + 1);
            }
            return d;
        }
        string[] noise = { "Time", "time", "Frame", "frame", "Mouse", "mouse", "scroll", "Scroll", "Hover", "hover", "Steam", "steam", "Profiler", "Perf", "perf", "Log", "log", "Cache", "cache", "Material", "material", "Mat.", "MatPool", "View", "view", "Rect", "Path", "path", "generation", "Debug", "Rand.seed", "Rand.iterations", "Overlay", "overlay", "Hits", "Shadow", "Silhouette", "Graphic", "graphic", "Texture", "texture", "Icon", "icon", "Gizmo", "Architect", "Widget", "Tooltip", "CableRot", "beautyRelevantCells", "Language", "Translat", "Keyed", "Cursor", "cursor" };
        var a = Parse(mine);
        var b = Parse(other);
        var res = new List<string>();
        foreach (var kv in a.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (!b.TryGetValue(kv.Key, out string? bv) || bv == kv.Value) continue;
            if (noise.Any(n => kv.Key.Contains(n))) continue;
            if (kv.Value.StartsWith("obj:") && bv.StartsWith("obj:")) continue;
            res.Add($"{kv.Key}: {kv.Value} | {bv}");
            if (res.Count >= max) break;
        }
        return res;
    }
}
