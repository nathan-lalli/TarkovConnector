using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TarkovConnector.Core;

public enum TaskEventKind { Started = 10, Failed = 11, Finished = 12 }

/// <param name="Time">Local wall-clock time, as the game writes it.</param>
/// <param name="ProfileId">The character that was selected. Each season's character has its own.</param>
public sealed record TaskEvent(DateTime Time, GameMode Mode, string ProfileId, TaskEventKind Kind, string TaskId);

/// <summary>A character being selected in a mode.</summary>
public sealed record CharacterSighting(DateTime Time, GameMode Mode, string ProfileId);
public sealed record SessionLog(IReadOnlyList<TaskEvent> Events, IReadOnlyList<CharacterSighting> Characters);

/// <summary>Reads task progress from the log files the game writes. Never writes to them.</summary>
public static partial class GameLogs
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}")]
    private static partial Regex EntryStart();
    [GeneratedRegex(@"Session mode: ([^\s|]+)")]
    private static partial Regex SessionMode();
    [GeneratedRegex(@"\|\w*Profile\w* ProfileId:(\w+)")]
    private static partial Regex SelectedProfile();
    [GeneratedRegex(@"(application|notifications)(_\d+)?\.log$", RegexOptions.IgnoreCase)]
    private static partial Regex LogFile();
    [GeneratedRegex(@"log_(\d+\.\d+\.\d+_\d+-\d+-\d+)")]
    private static partial Regex SessionFolder();

    /// <summary>The game makes one folder per launch. Returns them oldest first.</summary>
    public static IReadOnlyList<string> SessionFolders(string logsFolder) => Directory.GetDirectories(logsFolder)
        .Select(d => (Folder: d, Match: SessionFolder().Match(Path.GetFileName(d))))
        .Where(x => x.Match.Success && DateTime.TryParseExact(x.Match.Groups[1].Value, "yyyy.MM.dd_H-mm-ss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        .OrderBy(x => DateTime.ParseExact(x.Match.Groups[1].Value, "yyyy.MM.dd_H-mm-ss", CultureInfo.InvariantCulture))
        .Select(x => x.Folder).ToList();

    public static IReadOnlyList<FileInfo> RelevantFiles(string sessionFolder) =>
        new DirectoryInfo(sessionFolder).GetFiles("*.log").Where(f => LogFile().IsMatch(f.Name))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public static SessionLog ReadSession(string sessionFolder) => Parse(RelevantFiles(sessionFolder).Select(f =>
    {
        // The game may still be writing to this file.
        using var stream = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }));

    /// <summary>
    /// Merges the files of one session by time, so each task event is credited to the mode and character selected at that moment.
    /// Events before a mode and character are known are dropped rather than guessed at.
    /// </summary>
    public static SessionLog Parse(IEnumerable<string> files)
    {
        var events = new List<TaskEvent>();
        var characters = new List<CharacterSighting>();
        GameMode? mode = null;
        string? profile = null;
        foreach (var (time, line, json) in files.SelectMany(Entries).OrderBy(e => e.Time))
        {
            if (SessionMode().Match(line) is { Success: true } m)
            {
                // The matching character is logged after the mode; don't carry the old one across.
                var next = ParseMode(m.Groups[1].Value);
                if (next != mode) profile = null;
                mode = next;
            }
            else if (SelectedProfile().Match(line) is { Success: true } p)
            {
                profile = p.Groups[1].Value;
                if (mode is { } selected) characters.Add(new CharacterSighting(time, selected, profile));
            }
            else if (mode is { } inMode && profile is not null && json is not null
                && line.Contains("ChatMessageReceived", StringComparison.Ordinal) && ReadTaskMessage(json) is var (kind, task))
                events.Add(new TaskEvent(time, inMode, profile, kind, task));
        }
        return new SessionLog(events, characters);
    }

    private static GameMode? ParseMode(string text) => text.ToLowerInvariant() switch
    {
        "regular" or "pvp" => GameMode.Pvp,
        "pve" => GameMode.Pve,
        "pvpseason" or "seasonal" or "szn" => GameMode.Seasonal,
        _ => null,
    };

    private static IEnumerable<(DateTime Time, string Line, string? Json)> Entries(string text)
    {
        string? header = null;
        StringBuilder? json = null;
        var closed = false;
        foreach (var line in text.Split('\n').Select(l => l.TrimEnd('\r')).Append(null))
        {
            if (line is null || EntryStart().IsMatch(line))
            {
                if (header is not null && DateTime.TryParseExact(header[..23], "yyyy-MM-dd HH:mm:ss.fff",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    yield return (time, header, closed ? json!.ToString() : null);
                (header, json, closed) = (line, null, false);
            }
            else if (json is null)
            {
                if (!line.StartsWith('{')) continue;
                json = new StringBuilder(line);
                closed = line.TrimEnd().EndsWith('}');
            }
            else if (!closed)
            {
                json.Append('\n').Append(line);
                closed = line.StartsWith('}');
            }
        }
    }

    private static (TaskEventKind Kind, string TaskId)? ReadTaskMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("type", out var type) && type.TryGetInt32(out var number)
                && Enum.IsDefined((TaskEventKind)number)
                && message.TryGetProperty("templateId", out var template) && template.GetString() is { Length: > 0 } id)
                return ((TaskEventKind)number, id.Split(' ')[0]); // Written as "<task ID> <message>".
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { /* Damaged or half-written entry. */ }
        return null;
    }
}

/// <summary>Task counts found in the logs. Unrecognised ones are mostly daily and weekly tasks, which aren't tracked.</summary>
public sealed record LogSummary(int Finished, int Started, int Failed, int Unrecognised);

public static class LogImport
{
    public static LogSummary Summarise(Catalog catalog, IEnumerable<TaskEvent> events)
    {
        var outcomes = Outcomes(events);
        int Count(TaskEventKind kind) => outcomes.Count(o => o.Value == kind && catalog.Tasks.ContainsKey(o.Key));
        return new LogSummary(Count(TaskEventKind.Finished), Count(TaskEventKind.Started), Count(TaskEventKind.Failed),
            outcomes.Count(o => !catalog.Tasks.ContainsKey(o.Key)));
    }

    /// <summary>
    /// Applies the latest outcome of each task to the player. Only adds progress: a task already marked complete stays
    /// complete, because older logs may be missing the entry that finished it.
    /// </summary>
    public static void Apply(Catalog catalog, PlayerState player, IEnumerable<TaskEvent> events)
    {
        var outcomes = Outcomes(events).Where(o => catalog.Tasks.ContainsKey(o.Key)).ToLookup(o => o.Value, o => o.Key);
        foreach (var id in outcomes[TaskEventKind.Finished]) player.CompleteTask(catalog, id);
        foreach (var id in outcomes[TaskEventKind.Started])
            if (!player.CompletedTasks.Contains(id)) player.StartTask(catalog, id);
        foreach (var id in outcomes[TaskEventKind.Failed])
            if (!player.CompletedTasks.Contains(id))
            {
                player.ActiveTasks.Remove(id);
                player.FailedTasks.Add(id);
            }
    }

    private static Dictionary<string, TaskEventKind> Outcomes(IEnumerable<TaskEvent> events) =>
        events.OrderBy(e => e.Time).GroupBy(e => e.TaskId).ToDictionary(g => g.Key, g => g.Last().Kind);
}
