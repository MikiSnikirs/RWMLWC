using System;
using System.Collections;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RWMLWC.Client.Sim;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.SessionView;

/// <summary>
/// Общий снимок (вход игрока, лечение расхождения) перезагружает мир у всех. Тем, кто его не вызывал,
/// вместо экрана загрузки показывается застывший последний кадр игры и надпись «синхронизация мира»
/// (просьба владельца 15.11); после загрузки возвращаются та же карта, место камеры и вид мира.
/// Тот, кто вызвал (вошедший игрок), видит обычный экран загрузки.
/// </summary>
public static class SyncCurtain
{
    private static Texture2D? frozenFrame;
    private static Texture2D? grayFrame;
    private static bool grayTried;
    private static string text = "";
    private static bool active;

    // Обесцвечивание: пока идёт синхронизация, кадр медленно теряет цвет; после — цвет так же плавно возвращается.
    private const float FadeInSeconds = 2.5f, FadeOutSeconds = 1.5f;
    private static float shownAt = -1f;
    private static float fadeOutStart = -1f;
    private static float fadeOutFrom;

    // Что вернуть после загрузки.
    private static int mapId = -1;
    private static Vector3 cameraPos;
    private static float cameraSize;
    private static bool worldView;
    private static bool restorePending;

    public static bool Active => active;

    private static bool shotTaken;

    /// <summary>Тестовые прогоны: снимок экрана игрой в файл данных (проверка, как это выглядит).</summary>
    internal static void TestShot(string name)
    {
        if (!RWMLWC.Client.World.CaravanSelfTest.ArmKey("caravantest=1"))
        {
            return;
        }
        try
        {
            string path = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", name + ".png");
            ScreenCapture.CaptureScreenshot(path);
            TestAutomation.Note("screenshot: " + name);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Перед загрузкой снимка: снять кадр в конце этого кадра, запомнить вид, затем выполнить <paramref name="load"/>.
    /// <paramref name="showCurtain"/> — показывать ли застывший кадр (false — обычный экран загрузки).
    /// </summary>
    public static void BeforeReload(bool showCurtain, string reason, Action load)
    {
        Remember();
        restorePending = true;
        if (!showCurtain || Find.Root == null)
        {
            load();
            return;
        }
        text = reason;
        Find.Root.StartCoroutine(CaptureThenLoad(load));
    }

    private static IEnumerator CaptureThenLoad(Action load)
    {
        yield return new WaitForEndOfFrame();
        try
        {
            frozenFrame = ScreenCapture.CaptureScreenshotAsTexture();
            DestroyGray();
            fadeOutStart = -1f;
            shownAt = Time.realtimeSinceStartup;
            active = true;
            shotTaken = false;
            TestAutomation.Note($"curtain: shown ({text}), map {mapId}, world view {worldView}");
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] кадр для экрана синхронизации не снят: " + ex.Message);
        }
        load();
    }

    private static void Remember()
    {
        try
        {
            worldView = WorldRendererUtility.WorldSelected;
            Map? map = Find.CurrentMap;
            mapId = map?.uniqueID ?? -1;
            cameraPos = Find.CameraDriver.MapPosition.ToVector3Shifted();
            cameraSize = Find.CameraDriver.ZoomRootSize;
        }
        catch (Exception)
        {
            mapId = -1;
        }
    }

    /// <summary>Первый кадр после загрузки снимка: вернуть карту, камеру и вид; убрать занавес.</summary>
    public static void AfterReload()
    {
        if (active && grayFrame != null)
        {
            // Возврат цвета: чёрно-белый кадр поверх живой игры (под интерфейсом) плавно гаснет.
            fadeOutFrom = GrayAmount();
            fadeOutStart = Time.realtimeSinceStartup;
        }
        else
        {
            DestroyGray();
        }
        active = false;
        if (frozenFrame != null)
        {
            UnityEngine.Object.Destroy(frozenFrame);
            frozenFrame = null;
        }
        if (!restorePending)
        {
            return;
        }
        restorePending = false;
        try
        {
            Map? map = mapId >= 0 ? Find.Maps.Find(m => m.uniqueID == mapId) : null;
            if (map != null)
            {
                Current.Game.CurrentMap = map;
                Find.CameraDriver.SetRootPosAndSize(cameraPos, cameraSize);
            }
            TestAutomation.Note($"curtain: view restored — map {(map != null ? map.uniqueID : -1)}, world view {worldView}");
            if (worldView)
            {
                CameraJumper.TryShowWorld();
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] вид после синхронизации не восстановлен: " + ex.Message);
        }
    }

    /// <summary>Доля чёрно-белого во время синхронизации: плавно от 0 до 1 за FadeInSeconds.</summary>
    private static float GrayAmount()
    {
        float k = Mathf.Clamp01((Time.realtimeSinceStartup - shownAt) / FadeInSeconds);
        return k * k * (3f - 2f * k);
    }

    /// <summary>Чёрно-белая копия кадра (яркость по весам BT.601). null — кадр нечитаем.</summary>
    private static Texture2D? MakeGray(Texture2D src)
    {
        try
        {
            Color32[] px = src.GetPixels32();
            for (int i = 0; i < px.Length; i++)
            {
                byte l = (byte)((px[i].r * 299 + px[i].g * 587 + px[i].b * 114) / 1000);
                px[i] = new Color32(l, l, l, 255);
            }
            Texture2D gray = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false);
            gray.SetPixels32(px);
            gray.Apply(false, true);
            return gray;
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] чёрно-белый кадр синхронизации не сделан: " + ex.Message);
            return null;
        }
    }

    private static void DestroyGray()
    {
        if (grayFrame != null)
        {
            UnityEngine.Object.Destroy(grayFrame);
            grayFrame = null;
        }
        grayTried = false;
        fadeOutStart = -1f;
    }

    /// <summary>Возврат цвета после синхронизации (вызывается до интерфейса, чтобы окна и кнопки были поверх).</summary>
    internal static void DrawFadeOut()
    {
        if (fadeOutStart < 0f || grayFrame == null || active)
        {
            return;
        }
        float a = fadeOutFrom * (1f - (Time.realtimeSinceStartup - fadeOutStart) / FadeOutSeconds);
        if (a <= 0f)
        {
            DestroyGray();
            return;
        }
        GUI.color = new Color(1f, 1f, 1f, a);
        GUI.DrawTexture(new Rect(0f, 0f, UI.screenWidth, UI.screenHeight), grayFrame, ScaleMode.StretchToFill);
        GUI.color = Color.white;
    }

    /// <summary>Рисует застывший кадр и надпись вместо экрана загрузки. true — нарисовано.</summary>
    internal static bool Draw()
    {
        if (!active)
        {
            return false;
        }
        Rect screen = new Rect(0f, 0f, UI.screenWidth, UI.screenHeight);
        if (frozenFrame != null)
        {
            GUI.DrawTexture(screen, frozenFrame, ScaleMode.StretchToFill);
            if (grayFrame == null && !grayTried)
            {
                grayTried = true; // не повторять полноэкранное чтение пикселей на каждом событии, если оно не удалось
                grayFrame = MakeGray(frozenFrame);
            }
            if (grayFrame != null)
            {
                GUI.color = new Color(1f, 1f, 1f, GrayAmount());
                GUI.DrawTexture(screen, grayFrame, ScaleMode.StretchToFill);
                GUI.color = Color.white;
            }
        }
        else
        {
            Widgets.DrawBoxSolid(screen, new Color(0f, 0f, 0f, 1f));
        }
        // Надпись — в центре экрана.
        Rect box = new Rect((UI.screenWidth - 460f) / 2f, (UI.screenHeight - 64f) / 2f, 460f, 64f);
        Widgets.DrawBoxSolid(box, new Color(0f, 0f, 0f, 0.75f));
        Text.Font = GameFont.Medium;
        Text.Anchor = TextAnchor.MiddleCenter;
        Widgets.Label(box, text);
        Text.Anchor = TextAnchor.UpperLeft;
        Text.Font = GameFont.Small;
        // Под надписью — ход получения мира (если ждём его от другого игрока или сервера).
        if (RWMLWC.Client.Sim.LockstepClient.SnapshotProgressLine() != null)
        {
            Rect bar = new Rect(box.x, box.yMax + 4f, box.width, 48f);
            Widgets.DrawBoxSolid(bar, new Color(0f, 0f, 0f, 0.75f));
            RWMLWC.Client.SessionView.SnapshotProgressBar.Draw(bar.ContractedBy(6f));
        }
        if (!shotTaken && Event.current.type == EventType.Repaint)
        {
            shotTaken = true;
            TestShot("curtain");
        }
        return true;
    }
}

/// <summary>После синхронизации: чёрно-белый кадр гаснет поверх игры, под интерфейсом (префикс — рисуется первым).</summary>
[HarmonyPatch(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI))]
internal static class Patch_UIRootPlay_CurtainFadeOut
{
    /// <summary>
    /// Пока под застывшим кадром идёт загрузка снимка, интерфейс игры не работает: загрузка в другом потоке уже
    /// уничтожает карты, а клик по карте (меню приказов) читал её память — AccessViolationException и вылет игры
    /// (игра пользователя 04.12 14:26). Штатный экран загрузки сам перехватывает ввод; застывший кадр — нет.
    /// </summary>
    private static bool Prefix()
    {
        if (SyncCurtain.Active && LongEventHandler.AnyEventNowOrWaiting)
        {
            return false;
        }
        SyncCurtain.DrawFadeOut();
        return true;
    }
}

/// <summary>Во время загрузки снимка — застывший кадр вместо экрана загрузки (для тех, кто её не вызывал).</summary>
[HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.LongEventsOnGUI))]
internal static class Patch_LongEventsOnGUI_Curtain
{
    private static bool Prefix()
    {
        if (!SyncCurtain.Draw())
        {
            return true;
        }
        // Клики и клавиши во время загрузки никуда не идут (см. Patch_UIRootPlay_CurtainFadeOut).
        Event e = Event.current;
        if (e != null && (e.isMouse || e.isKey || e.type == EventType.ScrollWheel))
        {
            e.Use();
        }
        return false;
    }
}

/// <summary>Карта в стазисе: затемнение и надпись, чтобы было видно, почему всё замерло.</summary>
internal static class StasisBanner
{
    private static bool shot;

    public static void OnGUI()
    {
        Map? map = Find.CurrentMap;
        if (!LockstepClient.InSession || map == null || WorldRendererUtility.WorldSelected || !PerMapSim.IsFrozen(map))
        {
            return;
        }
        Widgets.DrawBoxSolid(new Rect(0f, 0f, UI.screenWidth, UI.screenHeight), new Color(0.05f, 0.1f, 0.2f, 0.35f));
        Rect box = new Rect((UI.screenWidth - 520f) / 2f, 80f, 520f, 54f);
        Widgets.DrawBoxSolid(box, new Color(0f, 0f, 0f, 0.7f));
        Text.Anchor = TextAnchor.MiddleCenter;
        if (!shot && Event.current.type == EventType.Repaint)
        {
            shot = true;
            SyncCurtain.TestShot("stasis-banner");
        }
        Widgets.Label(box, $"Колония «{map.Parent?.LabelCap}» в стазисе: её игроков нет в сети.\nВремя здесь стоит, пока кто-то из них не вернётся.");
        Text.Anchor = TextAnchor.UpperLeft;
    }
}
