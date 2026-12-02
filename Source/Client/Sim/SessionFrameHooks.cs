using Verse;

namespace RWMLWC.Client.Sim;

/// <summary>
/// Кадровые хуки сессии — из <c>GameComponentUpdate</c>, а не из отрисовки интерфейса карты.
/// Раньше они звались из postfix <c>MapInterfaceOnGUI_AfterMainTabs</c>: не работали в виде мира
/// и пропадали, когда игра не рисует интерфейс карты (тихое тестовое окно на 1.7.5013; ожидание
/// отрисовки долгим событием). Логика сессии не должна зависеть от того, рисуется ли карта.
/// Визуальные части (баннер стазиса, строка состояния) остались в OnGUI.
/// </summary>
public sealed class SessionFrameHooks : GameComponent
{
    public SessionFrameHooks(Game game)
    {
    }

    public override void GameComponentUpdate()
    {
        if (Current.ProgramState == ProgramState.Playing && Current.Game != null)
        {
            // Вне сессии: открыть сессию после «Создать игру» из сейва, подключиться к серверу без мира после
            // создания колонии. С переносом хуков сюда (cf5e841) это стояло за проверкой сессии и не срабатывало.
            RWMLWC.Client.Net.NetworkGameMenu.Frame();
            // Обрыв замечается вне сессии: после переноса хуков (cf5e841) это стояло за проверкой сессии,
            // и окно «Связь потеряна» не появлялось.
            RWMLWC.Client.Net.Reconnect.Frame();
        }
        if (!LockstepClient.InSession || Current.ProgramState != ProgramState.Playing || Current.Game == null)
        {
            return;
        }
        RoofCountIsolation.ProbeFrame();
        MapEvents.Frame();
        RWMLWC.Client.Maps.MapAccess.AutoGrantCoauthors();
        RWMLWC.Client.SessionView.ChatSelfTest.Frame();
        RWMLWC.Client.Absence.IdleAlarm.Frame();
        RWMLWC.Client.World.CaravanSelfTest.Frame();
        RWMLWC.Client.World.ColonyChoice.Frame();
        RWMLWC.Client.Input.SharedWindows.Frame();
    }
}