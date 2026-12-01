using System;
using System.IO;
using HarmonyLib;
using RimWorld.IO;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Описание языка (LanguageInfo.xml) игра берёт из первого по порядку загрузки мода с папкой Languages/&lt;язык&gt;
/// (LoadedLanguage.LoadMetadata). Если у этого мода в папке перевода нет LanguageInfo.xml, игра берёт пустое описание:
/// языковой модуль по умолчанию вместо, например, LanguageWorker_Russian. Тогда ломаются склонения и {N_numCase ...}
/// пишет ошибку со стеком на каждый вызов — пачками каждый кадр (подсказка даты, «N дней»); 01.12 — фризы.
/// Так бывает, когда мод с переводом стоит выше самой игры (Pick Up And Haul — Continued, Dubs Performance Analyzer).
/// Здесь описание берётся из первой папки, где LanguageInfo.xml действительно есть.
/// </summary>
[HarmonyPatch(typeof(LoadedLanguage), nameof(LoadedLanguage.LoadMetadata))]
internal static class Patch_LoadedLanguage_LoadMetadata_RealInfo
{
    private static readonly AccessTools.FieldRef<LoadedLanguage, bool> IsReal = AccessTools.FieldRefAccess<LoadedLanguage, bool>("infoIsRealMetadata");
    private static readonly AccessTools.FieldRef<LoadedLanguage, string> Legacy = AccessTools.FieldRefAccess<LoadedLanguage, string>("legacyFolderName");
    private static readonly AccessTools.FieldRef<LoadedLanguage, LanguageWorker> Worker = AccessTools.FieldRefAccess<LoadedLanguage, LanguageWorker>("workerInt");

    private static bool Prefix(LoadedLanguage __instance)
    {
        try
        {
            if (__instance.info != null && IsReal(__instance)) return false;
            string skipped = "";
            foreach (ModContentPack mod in LoadedModManager.RunningMods)
            {
                foreach (string folder in mod.foldersToLoadDescendingOrder)
                {
                    string languages = Path.Combine(folder, "Languages");
                    if (!new DirectoryInfo(languages).Exists) continue;
                    foreach (VirtualDirectory dir in AbstractFilesystem.GetDirectories(languages, "*", SearchOption.TopDirectoryOnly))
                    {
                        if (dir.Name != __instance.folderName && dir.Name != Legacy(__instance)) continue;
                        if (!dir.FileExists("LanguageInfo.xml"))
                        {
                            if (skipped.Length == 0) skipped = mod.Name;
                            continue; // перевод мода без описания языка — описание не отсюда
                        }
                        LanguageInfo info = DirectXmlLoader.ItemFromXmlFile<LanguageInfo>(dir, "LanguageInfo.xml", resolveCrossRefs: false);
                        if (info.friendlyNameNative.NullOrEmpty() && dir.FileExists("FriendlyName.txt")) info.friendlyNameNative = dir.ReadAllText("FriendlyName.txt");
                        if (info.friendlyNameNative.NullOrEmpty()) info.friendlyNameNative = __instance.folderName;
                        if (info.friendlyNameEnglish.NullOrEmpty()) info.friendlyNameEnglish = __instance.folderName;
                        __instance.info = info;
                        IsReal(__instance) = true;
                        Worker(__instance) = null!;
                        if (skipped.Length > 0)
                            Log.Message($"[RWMLWC] язык {__instance.folderName}: описание взято из «{mod.Name}», а не из «{skipped}» (там перевод без LanguageInfo.xml — склонения ломались); модуль языка {info.languageWorkerClass.Name}");
                        return false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[RWMLWC] описание языка: " + ex.Message + " — как в игре");
        }
        return true;
    }
}
