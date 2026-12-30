using TarkovConnector.Core;
using static TarkovConnector.Tests.TestData;

namespace TarkovConnector.Tests;

public sealed class LogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tc-logs").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string App(string time, string message) => $"2026-12-27 {time}.000|1.4.0.0.1|Info|application|{message}\r\n";
    private static string Chat(string time, int type, string template, string tz = "") => $$"""
        2026-12-27 {{time}}.000{{tz}}|1.4.0.0.1|Info|push-notifications|Got notification | ChatMessageReceived
        {
          "type": "new_message",
          "message": {
            "type": {{type}},
            "templateId": "{{template}}",
            "text": "quest started"
          }
        }

        """;

    [Fact]
    public void Events_are_credited_to_the_mode_and_character_selected_at_the_time()
    {
        var app = App("10:00:00", "Session mode: PvpSeason") + App("10:00:01", "SelectProfile ProfileId:s2 AccountId:1")
            + App("12:00:00", "Session mode: Pve") + App("12:00:05", "SelectedProfile ProfileId:pve AccountId:1");
        var chat = Chat("09:00:00", 12, "early 0") + Chat("11:00:00", 12, "a successMessageText") + Chat("12:00:02", 12, "between 0") + Chat("13:00:00", 10, "b 0", " +03:00");
        var log = GameLogs.Parse([app, chat]);
        Assert.Equal([(GameMode.Seasonal, "s2", TaskEventKind.Finished, "a"), (GameMode.Pve, "pve", TaskEventKind.Started, "b")],
            log.Events.Select(e => (e.Mode, e.ProfileId, e.Kind, e.TaskId)));
        Assert.Equal(["s2", "pve"], log.Characters.Select(c => c.ProfileId));
    }

    [Fact]
    public void Other_messages_and_damaged_entries_are_skipped()
    {
        var app = App("10:00:00", "Session mode: Regular") + App("10:00:01", "PrepareSelectedProfileLocally ProfileId:p AccountId:1");
        var half = Chat("11:00:00", 12, "a 0");
        var chat = Chat("10:30:00", 1, "player 0") + Chat("10:31:00", 4, "flea 0")
            + "2026-12-27 10:32:00.000|1|Info|x|Got notification | ChatMessageReceived\n{\n not json\n}\n" + Chat("10:33:00", 11, "ok 0") + half[..(half.Length / 2)];
        Assert.Equal(["ok"], GameLogs.Parse([app, chat]).Events.Select(e => e.TaskId));
    }

    [Fact]
    public void Session_folders_sort_by_date_and_can_be_read_while_open()
    {
        var newer = Directory.CreateDirectory(Path.Combine(_dir, "log_2026.12.27_9-05-00_1.4.0.0")).FullName;
        var older = Directory.CreateDirectory(Path.Combine(_dir, "log_2026.12.26_21-05-00_1.4.0.0")).FullName;
        Directory.CreateDirectory(Path.Combine(_dir, "other"));
        Assert.Equal([older, newer], GameLogs.SessionFolders(_dir));

        File.WriteAllText(Path.Combine(newer, "2026.12.27_9-05-00_1.4.0.0 application_000.log"),
            App("10:00:00", "Session mode: Regular") + App("10:00:01", "SelectProfile ProfileId:p AccountId:1"));
        using var open = new FileStream(Path.Combine(newer, "2026.12.27_9-05-00_1.4.0.0 push-notifications_000.log"), FileMode.Create, FileAccess.Write, FileShare.Read);
        open.Write(Utf8(Chat("11:00:00", 12, "a 0")));
        open.Flush();
        Assert.Single(GameLogs.ReadSession(newer).Events);
    }

    private static TaskEvent Event(int hour, TaskEventKind kind, string task) => new(new DateTime(2026, 12, 27, hour, 0, 0), GameMode.Seasonal, "s2", kind, task);

    [Fact]
    public void Import_uses_the_latest_outcome_and_fills_in_earlier_tasks()
    {
        var c = Catalog([], [Task("a", []), Task("b", [], after: ["a"]), Task("d", []), Task("e", [])]);
        var p = new PlayerState();
        TaskEvent[] events = [Event(3, TaskEventKind.Started, "b"), Event(1, TaskEventKind.Started, "d"), Event(2, TaskEventKind.Finished, "d"),
            Event(4, TaskEventKind.Failed, "e"), Event(5, TaskEventKind.Finished, "daily")];
        LogImport.Apply(c, p, events);
        Assert.Equal(["a", "d"], p.CompletedTasks.Order());
        Assert.Equal(["b"], p.ActiveTasks);
        Assert.Equal(["e"], p.FailedTasks);
        Assert.Equal(new LogSummary(1, 1, 1, 1), LogImport.Summarise(c, events));
    }

    [Fact]
    public void Import_never_removes_progress()
    {
        var c = Catalog([], [Task("a", []), Task("b", [], after: ["a"])]);
        var p = new PlayerState { CompletedTasks = ["a", "b"] };
        LogImport.Apply(c, p, [Event(1, TaskEventKind.Started, "a"), Event(2, TaskEventKind.Failed, "b")]);
        Assert.Equal(["a", "b"], p.CompletedTasks.Order());
        Assert.Empty(p.ActiveTasks);
        Assert.Empty(p.FailedTasks);
    }
}
