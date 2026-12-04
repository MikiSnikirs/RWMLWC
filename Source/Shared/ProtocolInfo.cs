namespace RWMLWC.Shared;

/// <summary>
/// Общий контракт клиента и сервера.
/// Любое изменение сообщений протокола или форматов снимков повышает <see cref="ProtocolVersion"/>
/// и описывается в AGENT_LOG.md с пометкой КОНТРАКТ (см. AGENTS.md).
/// </summary>
public static class ProtocolInfo
{
    /// <summary>
    /// Версия протокола. 1 — протокол v0 (T-011): рукопожатие, команды, тик, снимок, хеш.
    /// 2 — права на карты (T-031): <c>Command.Required</c>, <c>MapClaim</c>, <c>GrantPermission</c>, <c>Permissions</c>, <c>CommandRejected</c>;
    /// версия сейва в <c>Hello</c>/<c>Welcome</c>, <c>Notice</c> (T-044); <c>SnapshotApplied</c> (поток снимка).
    /// 3 — состав сессии <c>Players</c> (с пингом); <c>NoticeCode.Desync</c> (T-034); <c>Ping</c>/<c>Pong</c>, <c>Chat</c> (T-025).
    /// 4 — отдающий мир в <c>Payload</c> команды 100, сохранение мира на сервер (101), лечение расхождения сервером (T-065).
    /// 5 — цвет игрока (<c>PlayerInfo.Color</c>, <c>ChooseColor</c>, <c>Notice ColorTaken</c>), курсор (<c>Cursor</c>) (T-064).
    /// 6 — пароль в <c>Hello</c> (T-068), простой игрока (<c>PlayerState</c>, <c>PlayerInfo.Idle</c>) и тревога (<c>Alarm</c>) (T-040).
    /// 7 — служебная команда 102 «игрок в сети / не в сети» (T-032), «управляющий» — права до возвращения владельца (T-042).
    /// 9 — <c>TickAck</c>: клиент сообщает свой тик раз в 10 тиков; сервер ограничивает отрыв часов в реальном времени (max_lead_ms).
    /// 10 — список модов: &lt;c&gt;Hello.ModIds&lt;/c&gt; и &lt;c&gt;Reject.ModIds&lt;/c&gt; (сервер запоминает список сессии и отдаёт его при несовпадении).
    /// 11 — настройки модов при входе: &lt;c&gt;Hello.ModConfigs&lt;/c&gt;, &lt;c&gt;Hello.AcceptConfigDiff&lt;/c&gt;, &lt;c&gt;Reject.ModConfigs&lt;/c&gt;, отказ &lt;c&gt;ModConfigMismatch&lt;/c&gt;;
    /// &lt;c&gt;Notice SnapshotTakeOver&lt;/c&gt;; отметка точки на карте &lt;c&gt;MapPing&lt;/c&gt;.
    /// </summary>
    /// 12 — &lt;c&gt;SpeedRequest.Explicit&lt;/c&gt;: скорость, выбранную игроком, сервер ставит всем (раньше — наименьшая из выбранных).
    /// 13 — &lt;c&gt;PlayerInfo.BehindMs&lt;/c&gt; и &lt;c&gt;PlayerInfo.HoldsClock&lt;/c&gt;: кто отстаёт и кого ждут часы; &lt;c&gt;Notice Kicked&lt;/c&gt;.
    /// 14 — части хеша мира (команды &lt;c&gt;cmds&lt;/c&gt;) и карты (свойства вещей); сервер пишет в &lt;c&gt;Notice Desync&lt;/c&gt;, какие части разошлись;
    /// отчёты об ошибке сервер пересылает остальным игрокам (&lt;c&gt;SnapshotChunk&lt;/c&gt; с &lt;c&gt;BugReportMapId&lt;/c&gt;, в &lt;c&gt;Tick&lt;/c&gt; — номер игрока).
    /// 15 — ползунки кнопок модов (SliderSync.SetSliderTarget в списке MethodCommands), реформа идеологии и др. окна (UiGapSync);
    /// 16 — ход симуляции изменён без смены формата: постоянный порядок клеток зон, форк Pick Up And Haul, цель турелей модов (0.0.3);
    /// 17 — клетка летящей пешки (PawnFlyer) считается в тике, а не при отрисовке (0.0.4);
    /// 18 — перенос температуры комнат и порядок комнат не срабатывают на вложенных вызовах перестройки регионов (0.0.5);
    /// 19 — команда «раздать мой мир» (редактор пешек), игровые изменения 0.0.6;
    /// 20 — синхронные методы RimHUD и путь полей пси-фокуса Multiplayer (номера и ключи команд Multiplayer API), 0.0.8;
    /// 21 — настройки YART сверяются частично (ModConfigSync.PartialSettings), перенос вещей и пауза заказов, 0.0.10;
    /// 22 — синхронные методы Combat Extended (модуль мультиплеера CE через наш API), 0.0.11;
    /// 23 — PlayerState.Busy: игрок занят перестройкой карты мира, часы его не ждут, 0.0.13;
    /// 24 — синхронный метод Romance on the Rim (отключить потребность), переподключение того же игрока, 0.0.15;
    /// 25 — планы карты в выделении автора и как владельцы кнопок (KPlan, RefPlan), 0.0.17;
    /// 26 — версия сборки RWMLWC в Hello (HelloMessage.ModVersion, отказ ModVersionMismatch); синхронные поля комплектов CE
    /// (0.0.25 добавил их в общий список полей Multiplayer API, номера полей у 0.0.24 и 0.0.25 различались), 0.0.26;
    public const int ProtocolVersion = 26;

    /// <summary>Идентификатор мода: packageId в About.xml и id экземпляра Harmony.</summary>
    public const string ModId = "MikiSnikirs.RWMLWC";

    /// <summary>Клиент и сервер могут работать вместе только при равных версиях протокола.</summary>
    public static bool IsCompatible(int otherProtocolVersion) => otherProtocolVersion == ProtocolVersion;
}
