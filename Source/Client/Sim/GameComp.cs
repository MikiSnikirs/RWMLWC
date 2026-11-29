using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Компонент игры с кэшем на текущую игру. <c>Game.GetComponent</c> — линейный поиск по списку компонентов (со сборкой
/// модов их десятки), а некоторые проверки (QuestSync.Active в префиксе Thing.DoTick) идут на каждую вещь в каждом тике.
/// Пустой результат не кэшируется: при загрузке компонент может появиться позже.
/// </summary>
internal static class GameComp<T> where T : GameComponent
{
    private static Game? game;
    private static T? comp;

    public static T? Get()
    {
        Game? g = Current.Game;
        if (g == null)
        {
            return null;
        }
        if (!ReferenceEquals(g, game) || comp == null)
        {
            game = g;
            comp = g.GetComponent<T>();
        }
        return comp;
    }
}
