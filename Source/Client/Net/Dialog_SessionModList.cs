using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RWMLWC.Client.Sim;
using RWMLWC.Shared;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.Net;

/// <summary>
/// Сервер отказал: список модов не совпадает с сессией, и сервер прислал свой. Окно показывает разницу и
/// ставит список сессии (те же моды в том же порядке), сохраняет его и перезапускает игру; после перезапуска
/// подключение к тому же серверу или другу начинается само (<see cref="JoinMemory"/>).
/// Прежний список сохраняется в <c>RWMLWC/ModsConfig-before-session.xml</c>.
/// </summary>
public class Dialog_SessionModList : RWMLWC.Client.SessionView.ModWindow
{
    private readonly List<string> _session;
    private readonly ModListDiff _diff;
    // Нет у игрока среди включённых: установлены (включатся) и не установлены вовсе.
    private readonly List<string> _toEnable, _notInstalled;
    private readonly List<string> _mine;
    private readonly HashSet<string> _toEnableSet, _notInstalledSet, _extraSet, _misplaced;
    private Vector2 _scroll;
    private bool _autoChecked;

    // Не шире и не выше экрана (кнопки внизу должны быть видны при любом разрешении).
    public override Vector2 InitialSize => new Vector2(Mathf.Min(980f, UI.screenWidth - 20f), Mathf.Min(700f, UI.screenHeight - 20f));

    public Dialog_SessionModList(List<string> sessionModIds)
    {
        _session = sessionModIds;
        _mine = LockstepClient.ModIds();
        _diff = ModListDiff.Compare(sessionModIds, _mine);
        _toEnable = _diff.Missing.Where(id => Resolve(id) != null).ToList();
        _notInstalled = _diff.Missing.Where(id => Resolve(id) == null).ToList();
        _toEnableSet = new HashSet<string>(_toEnable);
        _notInstalledSet = new HashSet<string>(_notInstalled);
        _extraSet = new HashSet<string>(_diff.Extra);
        _misplaced = Misplaced(sessionModIds, _mine);
        TestAutomation.Note($"modlist: session {sessionModIds.Count}, to enable {_toEnable.Count}, not installed {_notInstalled.Count}, extra {_diff.Extra.Count}, order differs {_diff.OrderDiffers}");
        doCloseX = true;
        closeOnClickedOutside = false;
        absorbInputAroundWindow = true;
        forcePause = false;
    }

    private static string BackupPath => Path.Combine(GenFilePaths.SaveDataFolderPath, "RWMLWC", "ModsConfig-before-session.xml");

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 34f), "Моды не совпадают с сессией");
        Text.Font = GameFont.Small;
        float y = inRect.y + 38f;

        var parts = new List<string>();
        if (_notInstalled.Count > 0) parts.Add($"не установлены: {_notInstalled.Count}");
        if (_toEnable.Count > 0) parts.Add($"включатся: {_toEnable.Count}");
        if (_diff.Extra.Count > 0) parts.Add($"выключатся: {_diff.Extra.Count}");
        if (_diff.OrderDiffers) parts.Add($"не на своём месте: {_misplaced.Count}");
        if (_diff.OrderDiffers && _misplaced.Count == 0) parts.Add("порядок");
        string intro = (parts.Count > 0 ? "Отличия: " + string.Join(", ", parts) + ". " : "")
            + (_notInstalled.Count == 0
                ? "Кнопка внизу поставит список как справа, сохранит его и перезапустит игру; после перезапуска подключение начнётся само."
                : "Моды, отмеченные красным справа, у вас не установлены — установите их и подключитесь снова.");
        float h = Text.CalcHeight(intro, inRect.width);
        Widgets.Label(new Rect(inRect.x, y, inRect.width, h), intro);
        y += h + 6f;

        float colW = (inRect.width - 16f - 10f) / 2f;
        Text.Font = GameFont.Tiny;
        GUI.color = Color.gray;
        Widgets.Label(new Rect(inRect.x, y, colW, 20f), $"У вас ({_mine.Count}) — по порядку загрузки");
        Widgets.Label(new Rect(inRect.x + colW + 10f, y, colW, 20f), $"На сервере ({_session.Count})");
        GUI.color = Color.white;
        y += 20f;

        float listBottom = inRect.yMax - 96f;
        const float RowH = 20f;
        int rows = Math.Max(_mine.Count, _session.Count);
        var outer = new Rect(inRect.x, y, inRect.width, listBottom - y);
        var view = new Rect(0f, 0f, outer.width - 16f, rows * RowH);
        Widgets.BeginScrollView(outer, ref _scroll, view);
        int first = Mathf.Max(0, Mathf.FloorToInt(_scroll.y / RowH));
        int last = Mathf.Min(rows - 1, Mathf.CeilToInt((_scroll.y + outer.height) / RowH));
        for (int i = first; i <= last; i++)
        {
            if (i % 2 == 1) Widgets.DrawBoxSolid(new Rect(0f, i * RowH, view.width, RowH), new Color(1f, 1f, 1f, 0.03f));
            if (i < _mine.Count) DrawRow(new Rect(0f, i * RowH, colW, RowH), i, _mine[i], MineColor(_mine[i]));
            if (i < _session.Count) DrawRow(new Rect(colW + 10f, i * RowH, colW, RowH), i, _session[i], SessionColor(_session[i]));
        }
        GUI.color = Color.white;
        Widgets.EndScrollView();
        Text.Font = GameFont.Tiny;

        // Легенда цветов.
        float ly = listBottom + 4f;
        float lx = inRect.x;
        foreach ((string label, Color color) in new[]
        {
            ("нет у вас", Red), ("включится", Green), ("выключится", Gray), ("не на своём месте", Yellow),
        })
        {
            GUI.color = color;
            float w = Text.CalcSize("■ " + label).x + 14f;
            Widgets.Label(new Rect(lx, ly, w, 20f), "■ " + label);
            lx += w;
        }
        GUI.color = Color.gray;
        Widgets.Label(new Rect(inRect.x, ly + 20f, inRect.width, 20f), "Ваш прежний список модов сохраняется в " + BackupPath);
        GUI.color = Color.white;
        Text.Font = GameFont.Small;

        bool canApply = _notInstalled.Count == 0;
        if (!_autoChecked)
        {
            _autoChecked = true;
            // Тест: метка modlistapply=1 — нажать кнопку сразу.
            if (canApply && RWMLWC.Client.World.CaravanSelfTest.ArmKey("modlistapply=1"))
            {
                TestAutomation.Note("modlist: applying the session list (modlistapply=1)");
                Apply();
                return;
            }
        }
        var apply = new Rect(inRect.x, inRect.yMax - 36f, inRect.width * 0.62f, 36f);
        if (Widgets.ButtonText(apply, "Поставить моды как на сервере и перезапустить", active: canApply) && canApply) Apply();
        if (Widgets.ButtonText(new Rect(apply.xMax + 10f, apply.y, inRect.xMax - apply.xMax - 10f, 36f), "Закрыть")) Close();
    }

    private static readonly Color Red = new Color(1f, 0.45f, 0.45f);
    private static readonly Color Green = new Color(0.55f, 0.9f, 0.55f);
    private static readonly Color Yellow = new Color(1f, 0.85f, 0.4f);
    private static readonly Color Gray = new Color(0.6f, 0.6f, 0.6f);

    private static void DrawRow(Rect r, int index, string id, Color color)
    {
        GUI.color = color;
        string text = $"{index + 1}. {NameOf(id)}";
        Widgets.Label(r, text.Truncate(r.width));
        if (Mouse.IsOver(r)) TooltipHandler.TipRegion(r, text);
    }

    private Color MineColor(string id) =>
        _extraSet.Contains(id) ? Gray : _misplaced.Contains(id) ? Yellow : Color.white;

    private Color SessionColor(string id) =>
        _notInstalledSet.Contains(id) ? Red : _toEnableSet.Contains(id) ? Green : _misplaced.Contains(id) ? Yellow : Color.white;

    /// <summary>
    /// Общие моды, стоящие не на своём месте: убираем из обоих списков то, чего нет в другом, и сравниваем позиции.
    /// Отмечается и мод, и тот, с кем он поменялся местами, — так видно, какие моды переставить.
    /// </summary>
    private static HashSet<string> Misplaced(List<string> session, List<string> mine)
    {
        var inMine = new HashSet<string>(mine);
        var inSession = new HashSet<string>(session);
        List<string> s = session.Where(inMine.Contains).ToList();
        List<string> m = mine.Where(inSession.Contains).ToList();
        // Наибольшая общая подпоследовательность: что в неё вошло — стоит правильно относительно остальных;
        // не вошедшее — то, что надо переставить (один сдвинутый мод не красит весь хвост списка).
        int[,] len = new int[s.Count + 1, m.Count + 1];
        for (int i = s.Count - 1; i >= 0; i--)
            for (int j = m.Count - 1; j >= 0; j--)
                len[i, j] = s[i] == m[j] ? len[i + 1, j + 1] + 1 : Math.Max(len[i + 1, j], len[i, j + 1]);
        var keep = new HashSet<string>();
        for (int i = 0, j = 0; i < s.Count && j < m.Count;)
        {
            if (s[i] == m[j]) { keep.Add(s[i]); i++; j++; }
            else if (len[i + 1, j] >= len[i, j + 1]) i++;
            else j++;
        }
        return new HashSet<string>(s.Where(id => !keep.Contains(id)));
    }

    /// <summary>Имя мода для показа: «Имя (packageId)», если мод установлен.</summary>
    private static string NameOf(string id)
    {
        ModMetaData? mod = ModLister.AllInstalledMods.FirstOrDefault(m => string.Equals(m.PackageIdPlayerFacing, id, StringComparison.OrdinalIgnoreCase));
        return mod != null ? $"{mod.Name} ({id})" : id;
    }

    /// <summary>
    /// Установленная копия мода с этим packageId. Если копий несколько (папка Mods и Мастерская), берётся
    /// включённая сейчас, иначе — из папки Mods.
    /// </summary>
    private static ModMetaData? Resolve(string id)
    {
        List<ModMetaData> copies = ModLister.AllInstalledMods
            .Where(m => string.Equals(m.PackageIdPlayerFacing, id, StringComparison.OrdinalIgnoreCase)).ToList();
        return copies.FirstOrDefault(m => m.Active) ?? copies.FirstOrDefault(m => !m.OnSteamWorkshop) ?? copies.FirstOrDefault();
    }

    private void Apply()
    {
        var target = new List<string>();
        foreach (string id in _session)
        {
            ModMetaData? mod = Resolve(id);
            if (mod == null)
            {
                Messages.Message("RWMLWC: мод " + id + " не найден — список не изменён", RimWorld.MessageTypeDefOf.RejectInput, false);
                return;
            }
            target.Add(mod.PackageId.ToLowerInvariant());
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BackupPath)!);
            if (File.Exists(GenFilePaths.ModsConfigFilePath)) File.Copy(GenFilePaths.ModsConfigFilePath, BackupPath, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Warning("[RWMLWC] копия ModsConfig.xml не сохранена: " + e.Message);
        }
        ModsConfig.SetActiveToList(target);
        ModsConfig.Save();
        Log.Message($"[RWMLWC] поставлен список модов сессии ({target.Count}); перезапуск игры");
        JoinMemory.RequestRejoinAfterRestart();
        GenCommandLine.Restart();
    }
}
