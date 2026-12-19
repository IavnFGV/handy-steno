using HandySteno.Client;

namespace HandySteno.Overlay;

internal enum TrayAction { None, Start, Prepare, Stop, Exit, Menu, Records, Settings }

/// <summary>What the icon near the clock says and offers. None is shown as a gray line.</summary>
internal sealed record TrayState(bool Recording, string Tip, string Record, TrayAction Action, string Exit)
{
    internal TrayAction MenuRecord { get; init; }

    /// <param name="phase">Idle while the window offers a new recording, whatever was recorded before.</param>
    /// <param name="lost">The core cannot be told anything.</param>
    /// <param name="recording">Sound is being written, also when the core is lost but still alive.</param>
    public static TrayState Describe(Phase phase, bool lost, bool recording, bool canStart, bool closing)
    {
        var saving = phase == Phase.Saving && !lost || closing && recording;
        var (record, action) = phase switch
        {
            _ when saving => ("Сохраняем запись…", TrayAction.None),
            Phase.SaveFailed => ("Ошибка сохранения", TrayAction.None),
            _ when recording => ("Остановить запись", lost ? TrayAction.None : TrayAction.Stop),
            Phase.Done when !lost => ("Новая запись", closing ? TrayAction.None : TrayAction.Prepare),
            _ => ("Начать запись", canStart && !lost && !closing ? TrayAction.Start : TrayAction.None),
        };
        var tip = saving ? "Стенограф: сохраняем запись" : recording ? "Стенограф: идёт запись"
            : lost && !closing ? "Стенограф: обработка остановилась" : "Стенограф: запись не идёт";
        return new(recording, tip, record, action,
            recording && !closing ? "Остановить запись и выйти" : "Выйти")
        { MenuRecord = phase == Phase.Idle && !recording && !lost && !closing ? TrayAction.Prepare : action };
    }
}
