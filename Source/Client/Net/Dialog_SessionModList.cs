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
    private Vector2 _scroll;
    private bool _autoChecked;

    public override Vector2 InitialSize => new Vector2(620f, 560f);

    public Dialog_SessionModList(List<string> sessionModIds)
    {
        _session = sessionModIds;
        _diff = ModListDiff.Compare(sessionModIds, LockstepClient.ModIds());
        _toEnable = _diff.Missing.Where(id => Resolve(id) != null).ToList();
        _notInstalled = _diff.Missing.Where(id => Resolve(id) == null).ToList();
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

        string intro = _notInstalled.Count == 0
            ? "Все моды сессии у вас установлены. Кнопка ниже включит их в порядке сессии (остальные выключит), сохранит список и перезапустит игру; после перезапуска подключение начнётся само."
            : "Часть модов сессии у вас не установлена — подпишитесь на них или установите, затем снова подключитесь.";
        float h = Text.CalcHeight(intro, inRect.width);
        Widgets.Label(new Rect(inRect.x, y, inRect.width, h), intro);
        y += h + 6f;

        var lines = new List<(string text, Color color)>();
        if (_notInstalled.Count > 0)
        {
            lines.Add(($"Не установлены ({_notInstalled.Count}):", Color.white));
            foreach (string id in _notInstalled) lines.Add(("    " + id, new Color(1f, 0.45f, 0.45f)));
        }
        if (_toEnable.Count > 0)
        {
            lines.Add(($"Будут включены ({_toEnable.Count}):", Color.white));
            foreach (string id in _toEnable) lines.Add(("    " + NameOf(id), new Color(0.55f, 0.9f, 0.55f)));
        }
        if (_diff.Extra.Count > 0)
        {
            lines.Add(($"Будут выключены — их нет в сессии ({_diff.Extra.Count}):", Color.white));
            foreach (string id in _diff.Extra) lines.Add(("    " + NameOf(id), Color.gray));
        }
        if (_diff.OrderDiffers) lines.Add(("Порядок загрузки станет как в сессии.", Color.white));
        if (_diff.Same) lines.Add(("Моды и порядок уже совпадают с сессией (возможно, игра ещё не перезапущена после смены модов).", Color.white));

        float listBottom = inRect.yMax - 80f;
        var outer = new Rect(inRect.x, y, inRect.width, listBottom - y);
        var view = new Rect(0f, 0f, outer.width - 16f, lines.Count * 22f);
        Widgets.BeginScrollView(outer, ref _scroll, view);
        for (int i = 0; i < lines.Count; i++)
        {
            GUI.color = lines[i].color;
            Widgets.Label(new Rect(0f, i * 22f, view.width, 22f), lines[i].text);
        }
        GUI.color = Color.white;
        Widgets.EndScrollView();

        Text.Font = GameFont.Tiny;
        GUI.color = Color.gray;
        Widgets.Label(new Rect(inRect.x, listBottom + 4f, inRect.width, 30f), "Ваш прежний список модов сохраняется в " + BackupPath);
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
        if (Widgets.ButtonText(apply, "Поставить моды сессии и перезапустить", active: canApply) && canApply) Apply();
        if (Widgets.ButtonText(new Rect(apply.xMax + 10f, apply.y, inRect.xMax - apply.xMax - 10f, 36f), "Закрыть")) Close();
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
