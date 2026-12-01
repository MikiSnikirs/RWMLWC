using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RWMLWC.Client.SessionView;
using RWMLWC.Client.Sim;
using RWMLWC.Shared.Protocol;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RWMLWC.Client.Maps;

/// <summary>
/// Отметка точки на карте: кнопка из настроек мода (по умолчанию кнопка мыши 5) или Alt + левая кнопка мыши. У всех игроков в сессии на этой точке несколько секунд
/// пульсирует кольцо в цвете отметившего с его именем, а у других — сообщение, по которому камера переходит
/// к точке (в том числе с другой карты). Только интерфейс: на симуляцию не влияет, в общий порядок не входит.
/// </summary>
[StaticConstructorOnStartup]
public static class MapPings
{
    private const float ShowSeconds = 6f;

    private readonly struct Ping
    {
        public readonly int PlayerId, MapId;
        public readonly Vector3 At;
        public readonly float Started;
        public Ping(int playerId, int mapId, Vector3 at, float started) { PlayerId = playerId; MapId = mapId; At = at; Started = started; }
    }

    private static readonly List<Ping> pings = new List<Ping>();
    // Свои отправленные отметки за последние 3 с: не больше MaxPingsPer3Seconds (сервер ограничивает так же).
    private static readonly Queue<float> sentTimes = new Queue<float>();
    private const int PerPlayer = RWMLWC.Shared.Protocol.ProtocolLimits.MaxPingsPer3Seconds;

    // Кольцо рисуется своей текстурой (создаётся при старте в главном потоке).
    private static readonly Texture2D ring = MakeRing(128, 0.78f);
    private static readonly Texture2D dot = MakeRing(64, 0f);

    private static Texture2D MakeRing(int size, float inner)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
        float c = (size - 1) / 2f;
        var px = new Color[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float d = Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c)) / c;
                float a = Mathf.Clamp01((1f - d) * size * 0.25f) * Mathf.Clamp01((d - inner) * size * 0.25f + (inner <= 0f ? 1f : 0f));
                px[y * size + x] = new Color(1f, 1f, 1f, a);
            }
        tex.SetPixels(px);
        tex.Apply();
        return tex;
    }

    /// <summary>Alt + левая кнопка на карте: отметить точку. true — щелчок забран.</summary>
    internal static bool TryPingFromClick()
    {
        Event e = Event.current;
        if (!LockstepClient.InSession || e == null || e.type != EventType.MouseDown || e.button != 0 || !e.alt) return false;
        Map? map = Find.CurrentMap;
        if (map == null || WorldRendererUtility.WorldSelected) return false;
        e.Use();
        PingAtMouse(map);
        return true;
    }

    /// <summary>
    /// Раз в кадр на карте: нажата кнопка отметки из настроек мода (по умолчанию кнопка мыши 5). Не срабатывает,
    /// пока идёт ввод текста (чат, поле ввода) и пока открыто окно, перехватывающее ввод.
    /// </summary>
    internal static void Update()
    {
        KeyCode key = RwmlwcMod.Settings?.PingKey ?? KeyCode.None;
        if (key == KeyCode.None || !LockstepClient.InSession || !UnityEngine.Input.GetKeyDown(key)) return;
        if (GUIUtility.keyboardControl != 0 && key < KeyCode.Mouse0) return;
        if (Find.WindowStack.WindowsForcePause || Find.WindowStack.Windows.Any(w => w.absorbInputAroundWindow)) return;
        Map? map = Find.CurrentMap;
        if (map == null || WorldRendererUtility.WorldSelected) return;
        PingAtMouse(map);
    }

    private static void PingAtMouse(Map map)
    {
        float now = Time.realtimeSinceStartup;
        while (sentTimes.Count > 0 && now - sentTimes.Peek() >= 3f) sentTimes.Dequeue();
        if (sentTimes.Count >= PerPlayer) return; // не больше трёх за 3 с (сервер ограничивает так же)
        Vector3 at = TestAt ?? UI.MouseMapPosition();
        if (!at.ToIntVec3().InBounds(map)) return;
        sentTimes.Enqueue(now);
        LockstepClient.TrySend(new MapPingMessage { MapId = map.uniqueID, X = at.x, Z = at.z });
        Add(LockstepClient.PlayerId, map.uniqueID, at.x, at.z);
        TestAutomation.Note($"ping: sent map {map.uniqueID} at ({at.x:0.0}, {at.z:0.0})");
        SoundDefOf.Tick_High.PlayOneShotOnCamera();
    }

    /// <summary>Тест: точка вместо мыши.</summary>
    internal static Vector3? TestAt;

    /// <summary>Тест (метка pingtest=1): отметить центр карты.</summary>
    internal static void TestPing(float dx = 0f)
    {
        Map? map = Find.CurrentMap;
        if (map == null) return;
        TestAt = map.Center.ToVector3Shifted() + new Vector3(dx, 0f, 0f);
        if (dx == 0f) sentTimes.Clear();
        PingAtMouse(map);
        TestAt = null;
    }

    /// <summary>Отметка другого игрока (от сервера).</summary>
    internal static void Receive(MapPingMessage ping)
    {
        Add(ping.PlayerId, ping.MapId, ping.X, ping.Z);
        TestAutomation.Note($"ping: from player {ping.PlayerId} map {ping.MapId} at ({ping.X:0.0}, {ping.Z:0.0}), shown for this player: {pings.Count(p => p.PlayerId == ping.PlayerId)}");
        Map? map = Find.Maps?.FirstOrDefault(m => m.uniqueID == ping.MapId);
        if (map == null || Current.ProgramState != ProgramState.Playing) return;
        IntVec3 cell = new Vector3(ping.X, 0f, ping.Z).ToIntVec3();
        Messages.Message($"{SessionUi.NameOf(ping.PlayerId)} отмечает точку" + (map != Find.CurrentMap ? $" ({map.Parent?.LabelCap})" : ""),
            new LookTargets(new TargetInfo(cell, map)), MessageTypeDefOf.NeutralEvent, false);
    }

    private static void Add(int playerId, int mapId, float x, float z)
    {
        // У игрока на карте до трёх отметок одновременно: четвёртая убирает самую старую.
        List<Ping> own = pings.Where(p => p.PlayerId == playerId).ToList();
        if (own.Count >= PerPlayer) pings.Remove(own[0]);
        pings.Add(new Ping(playerId, mapId, new Vector3(x, 0f, z), Time.realtimeSinceStartup));
    }

    /// <summary>Нарисовать отметки на открытой карте (интерфейс, перерисовка).</summary>
    internal static void Draw()
    {
        if (pings.Count == 0) return;
        float now = Time.realtimeSinceStartup;
        pings.RemoveAll(p => now - p.Started > ShowSeconds);
        Map? map = Find.CurrentMap;
        if (map == null || WorldRendererUtility.WorldSelected) return;
        foreach (Ping p in pings)
        {
            if (p.MapId != map.uniqueID) continue;
            float age = now - p.Started;
            Vector2 center = ToScreen(p.At);
            float cellPx = (ToScreen(p.At + new Vector3(1f, 0f, 0f)) - center).magnitude;
            Color color = RemoteCursors.ColorOf(p.PlayerId);
            float fade = Mathf.Clamp01((ShowSeconds - age) / 1.5f);
            // Три волны расходятся от точки, по одной в секунду.
            for (int i = 0; i < 2; i++)
            {
                float phase = (age + i * 0.5f) % 1f;
                float radius = cellPx * (0.6f + phase * 2.6f);
                GUI.color = new Color(color.r, color.g, color.b, (1f - phase) * fade);
                GUI.DrawTexture(new Rect(center.x - radius, center.y - radius, radius * 2f, radius * 2f), ring);
            }
            float dotR = Mathf.Max(5f, cellPx * 0.35f);
            GUI.color = new Color(0f, 0f, 0f, 0.6f * fade);
            GUI.DrawTexture(new Rect(center.x - dotR - 1f, center.y - dotR - 1f, dotR * 2f + 2f, dotR * 2f + 2f), dot);
            GUI.color = new Color(color.r, color.g, color.b, fade);
            GUI.DrawTexture(new Rect(center.x - dotR, center.y - dotR, dotR * 2f, dotR * 2f), dot);
            GUI.color = Color.white;
            GenMapUI.DrawThingLabel(new Vector2(center.x, center.y + dotR + 12f), SessionUi.NameOf(p.PlayerId), color);
        }
        GUI.color = Color.white;
    }

    private static Vector2 ToScreen(Vector3 at)
    {
        Vector2 s = Find.Camera.WorldToScreenPoint(new Vector3(at.x, 0f, at.z)) / Prefs.UIScale;
        s.y = UI.screenHeight - s.y;
        return s;
    }
}

// Раньше остальных префиксов щелчка по карте (в том числе MapClickCommands): Alt + щелчок — отметка, а не выбор.
[HarmonyPatch(typeof(Selector), "HandleMapClicks")]
internal static class Patch_Selector_HandleMapClicks_Ping
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix() => !MapPings.TryPingFromClick();
}

[HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceUpdate))]
internal static class Patch_MapInterface_MapPingKey
{
    private static void Postfix() => MapPings.Update();
}

[HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_BeforeMainTabs))]
internal static class Patch_MapInterface_MapPings
{
    private static void Postfix()
    {
        if (Event.current.type == EventType.Repaint) MapPings.Draw();
    }
}
