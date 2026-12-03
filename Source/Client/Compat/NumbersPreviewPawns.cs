using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using RWMLWC.Client.Sim;

namespace RWMLWC.Client.Compat;

/// <summary>
/// Numbers (kNumbers): при первом открытии вкладки конструктор окна создаёт временных пешек (древний солдат,
/// трумбо) — PawnGenerator с родственными связями к пешкам игры, затем Destroy отправляет их мёртвыми в мир.
/// Делает это только открывший вкладку — десинк (ночной прогон 04.12 на снимке колонии пользователя: у открывшего
/// в мире +2 мёртвые пешки, у мирной пешки другое настроение). В сессии на время этих методов: связи не создаются,
/// пешка в мир не уходит, счётчики номеров и Rand после возвращаются. Без Numbers ничего не ставится.
/// </summary>
[StaticConstructorOnStartup]
internal static class NumbersPreviewPawns
{
    private static int depth;
    private static readonly FieldInfo[] idFields = AccessTools.GetDeclaredFields(typeof(UniqueIDsManager))
        .Where(f => f.FieldType == typeof(int) && !f.IsStatic).ToArray();

    internal static bool Active => depth > 0;

    static NumbersPreviewPawns()
    {
        Type? window = AccessTools.TypeByName("Numbers.MainTabWindow_Numbers");
        if (window == null) return;
        Harmony h = new Harmony("MikiSnikirs.RWMLWC.Numbers");
        int patched = 0;
        foreach (string name in new[] { "GetHumanLikeStatDefs", "PopulateLists" })
        {
            MethodInfo? m = AccessTools.Method(window, name);
            if (m == null) continue;
            h.Patch(m, prefix: new HarmonyMethod(typeof(NumbersPreviewPawns), nameof(Enter)),
                finalizer: new HarmonyMethod(typeof(NumbersPreviewPawns), nameof(Leave)));
            patched++;
        }
        if (patched == 0)
        {
            Log.Warning("[RWMLWC] Numbers: не найдены методы с временными пешками");
            return;
        }
        h.Patch(AccessTools.Method(typeof(PawnGenerator), nameof(PawnGenerator.GeneratePawn), new[] { typeof(PawnGenerationRequest) }),
            prefix: new HarmonyMethod(typeof(NumbersPreviewPawns), nameof(GeneratePrefix)));
        h.Patch(AccessTools.Method(typeof(WorldPawns), nameof(WorldPawns.PassToWorld)),
            prefix: new HarmonyMethod(typeof(NumbersPreviewPawns), nameof(PassToWorldPrefix)));
        h.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.Destroy)),
            prefix: new HarmonyMethod(typeof(NumbersPreviewPawns), nameof(DestroyPrefix)));
    }

    private static void Enter(out int[]? __state)
    {
        __state = null;
        if (!LockstepClient.InSession || Current.Game == null) return;
        UniqueIDsManager ids = Find.UniqueIDsManager;
        __state = idFields.Select(f => (int)f.GetValue(ids)).ToArray();
        Rand.PushState(0x4E756D62); // "Numb"
        depth++;
    }

    private static Exception? Leave(Exception? __exception, int[]? __state)
    {
        if (__state != null)
        {
            depth--;
            Rand.PopState();
            UniqueIDsManager ids = Find.UniqueIDsManager;
            for (int i = 0; i < idFields.Length; i++) idFields[i].SetValue(ids, __state[i]);
        }
        return __exception;
    }

    private static void GeneratePrefix(ref PawnGenerationRequest request)
    {
        if (Active) request.CanGeneratePawnRelations = false;
    }

    private static bool PassToWorldPrefix() => !Active;

    // Временные пешки не уничтожаются: в игру они не входили, а уничтожение шлёт уведомления (мир, фракция, моды).
    private static bool DestroyPrefix() => !Active;
}
