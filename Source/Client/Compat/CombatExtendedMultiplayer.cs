using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Combat Extended синхронизирует свои действия сам: методы с атрибутом [Multiplayer.SyncMethod] (выбор патронов,
/// перезарядка, режим огня, комплекты снаряжения, ремонт брони, цель ближнего боя, сошки, турели) и поля
/// [Multiplayer.SyncField] регистрирует модуль ModPatches/Multiplayer/Assemblies/MultiplayerCompat.dll. Игра грузит
/// его, только если включён мод rwmt.Multiplayer (LoadFolders.xml CE), — с RWMLWC он не грузился, и всё это
/// менялось только у нажавшего: жалобы 03.12 «выстрелил из пушки — десинк», «оружие после десинка в инвентаре»
/// (CE убирает оружие без патронов в инвентарь).
/// Здесь тот же модуль грузится и запускается через наш Multiplayer API, а флаг «мультиплеер есть» CE ставится.
/// Без CE ничего не делается; с настоящим Multiplayer модуль уже загружен игрой — тоже ничего.
/// </summary>
[StaticConstructorOnStartup]
internal static class CombatExtendedMultiplayer
{
    private const string CompatType = "CombatExtended.Compatibility.MultiplayerAPI.MultiplayerCompat";

    internal static bool Installed { get; private set; }

    static CombatExtendedMultiplayer()
    {
        ModContentPack? ce = LoadedModManager.RunningModsListForReading
            .FirstOrDefault(m => string.Equals(m.PackageId, "ceteam.combatextended", StringComparison.OrdinalIgnoreCase));
        if (ce == null) return;
        if (ce.assemblies.loadedAssemblies.Any(a => a.GetType(CompatType) != null)) return; // уже загружен игрой
        string path = Path.Combine(ce.RootDir, "ModPatches", "Multiplayer", "Assemblies", "MultiplayerCompat.dll");
        if (!File.Exists(path))
        {
            Log.Warning("[RWMLWC] Combat Extended: нет " + path + " — действия CE в сессии не синхронизируются");
            return;
        }
        try
        {
            Assembly asm = Assembly.Load(File.ReadAllBytes(path));
            Type type = asm.GetType(CompatType, throwOnError: true)!;
            object part = Activator.CreateInstance(type)!;
            AccessTools.Method(type, "SlowInit").Invoke(part, new object[] { ce });
            AccessTools.Field("CombatExtended.Compatibility.Multiplayer:isMultiplayerActive")?.SetValue(null, true);
            Installed = true;
            Log.Message("[RWMLWC] Combat Extended: модуль мультиплеера CE подключён");
        }
        catch (Exception ex)
        {
            Log.Error("[RWMLWC] Combat Extended: модуль мультиплеера не подключён: " + ex);
        }
    }
}
