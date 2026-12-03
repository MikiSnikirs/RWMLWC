using System.Collections.Generic;
using HarmonyLib;
using RWMLWC.Client.Input;
using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Закрытые письма — личное дело игрока: закрытие идёт мимо команд и меняет только свою ленту писем. Но общий снимок
/// после расхождения несёт ленту того, кто его отправил, и все письма, которые игрок уже закрыл, появлялись снова
/// (жалоба 03.12: «повторно выдаются все уведомления об ивентах, которые были закрыты»). Здесь запоминаются номера
/// писем, закрытых самим игроком, и после загрузки снимка они снова убираются из ленты (в архиве остаются).
/// </summary>
internal static class LocalLetterDismiss
{
    private static readonly HashSet<int> dismissed = new HashSet<int>();
    private static int worldKey;

    internal static int Count => dismissed.Count;

    private static int WorldKey() => Find.World?.info?.persistentRandomValue ?? 0;

    internal static void OnRemoved(Letter let)
    {
        if (!CommandBus.CaptureActive || let == null || Find.LetterStack == null || Find.LetterStack.LettersListForReading.Contains(let))
        {
            return; // не из интерфейса (тик, команда, загрузка) или удаление отменено
        }
        int key = WorldKey();
        if (key != worldKey)
        {
            dismissed.Clear();
            worldKey = key;
        }
        dismissed.Add(let.ID);
    }

    /// <summary>После загрузки общего снимка: убрать из ленты письма, которые игрок уже закрыл.</summary>
    internal static void AfterSnapshotLoad()
    {
        if (dismissed.Count == 0 || Find.LetterStack == null)
        {
            return;
        }
        if (WorldKey() != worldKey)
        {
            dismissed.Clear();
            return;
        }
        int removed = Find.LetterStack.LettersListForReading.RemoveAll(l => l != null && dismissed.Contains(l.ID));
        if (removed > 0)
        {
            TestAutomation.Note($"letters: removed {removed} already dismissed after snapshot");
        }
    }
}

[HarmonyPatch(typeof(LetterStack), nameof(LetterStack.RemoveLetter))]
internal static class Patch_LetterStack_RemoveLetter_LocalDismiss
{
    private static void Postfix(Letter let) => LocalLetterDismiss.OnRemoved(let);
}
