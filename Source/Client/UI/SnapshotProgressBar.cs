using RWMLWC.Client.Sim;
using UnityEngine;
using Verse;

namespace RWMLWC.Client.SessionView;

/// <summary>Полоса загрузки мира от сервера или игрока (окна подключения и шторка синхронизации).</summary>
public static class SnapshotProgressBar
{
    private static readonly Texture2D Fill = SolidColorMaterials.NewSolidColorTexture(new Color(0.35f, 0.65f, 0.95f, 0.9f));
    private static readonly Texture2D Back = SolidColorMaterials.NewSolidColorTexture(new Color(0f, 0f, 0f, 0.4f));

    /// <summary>Нарисовать подпись и полосу; возвращает занятую высоту (0 — мир не загружается).</summary>
    public static float Draw(Rect r)
    {
        if (LockstepClient.SnapshotProgressLine() is not { } p) return 0f;
        Text.Font = GameFont.Small;
        float h = Text.CalcHeight(p.text, r.width);
        Widgets.Label(new Rect(r.x, r.y, r.width, h), p.text);
        Widgets.FillableBar(new Rect(r.x, r.y + h + 2f, r.width, 16f), p.fraction, Fill, Back, true);
        return h + 20f;
    }
}
