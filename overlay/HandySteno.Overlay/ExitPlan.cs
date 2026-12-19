using HandySteno.Client;

namespace HandySteno.Overlay;

/// <summary>What exiting from the tray menu would cut short. Closing a window never exits: it hides to the tray.</summary>
internal static class ExitPlan
{
    /// <summary>The work that exiting now would cut short, in words.</summary>
    public static IReadOnlyList<string> Pending(Phase phase, bool files, string? minutes)
    {
        var pending = new List<string>();
        if (phase == Phase.Saving) pending.Add("сохраняется звонок");
        if (phase == Phase.SaveFailed) pending.Add("звонок ещё не сохранён");
        if (files) pending.Add("расшифровываются файлы");
        if (minutes is "updating" or "finishing" or "retrying") pending.Add("дописывается протокол");
        return pending;
    }

    public static string Question(IReadOnlyList<string> pending) =>
        $"Ещё не закончено: {string.Join(", ", pending)}.\n\n" +
        "Да — выйти сейчас.\n" +
        "Нет — доделать в фоне: программа останется у значка у часов, работа продолжится.";
}
