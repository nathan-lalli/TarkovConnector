using System.Text.Json;
using TarkovConnector.Core;

namespace TarkovConnector.App;

public sealed record LogStatus(
    string? Folder, string? CustomFolder, IReadOnlyList<GameMode> Tracking, string? Problem, int Revision, string? LastUpdate);
public sealed record LogPreview(bool CharacterSeen, bool NewCharacter, LogSummary Summary, DateTime? First, DateTime? Last);

/// <summary>Imports past task progress from the game's logs, then follows them while the app runs.</summary>
public sealed class LogTracker(GameService game, string dataDirectory, ILogger<LogTracker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private sealed record Config(string? LogsFolder);

    private readonly string _configFile = Path.Combine(dataDirectory, "logs.json");
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, (long Size, SessionLog Log)> _sessions = [];
    private string? _custom, _folder;
    public LogStatus Status { get; private set; } = new(null, null, [], null, 0, null);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield(); // Don't hold up the web page while reading a long history.
        try { if (File.Exists(_configFile)) _custom = JsonSerializer.Deserialize<Config>(await File.ReadAllBytesAsync(_configFile, ct))?.LogsFolder; }
        catch (JsonException e) { log.LogWarning(e, "Ignoring unreadable {File}", _configFile); }

        using var timer = new PeriodicTimer(Interval);
        do
        {
            await _lock.WaitAsync(ct);
            try
            {
                var problem = await FollowAsync();
                if (Status.Problem != problem) Status = Status with { Problem = problem };
            }
            catch (Exception e)
            {
                // Files can be briefly unavailable while the game rotates them, so keep trying.
                if (Status.Problem != e.Message) log.LogWarning(e, "Could not read the game logs");
                Status = Status with { Problem = $"Couldn't read the game logs: {e.Message}" };
            }
            finally { _lock.Release(); }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    /// <returns>What is wrong with the folder, or null if it was saved.</returns>
    public async Task<string?> SetFolderAsync(string? folder)
    {
        if (folder is not null)
        {
            if (!Directory.Exists(folder)) return "That folder doesn't exist.";
            folder = LogFolderLocator.LogsIn(folder) ?? folder;
            if (GameLogs.SessionFolders(folder).Count == 0) return "There are no Tarkov logs in that folder.";
        }
        await _lock.WaitAsync();
        try
        {
            Directory.CreateDirectory(dataDirectory);
            await AtomicFile.WriteAsync(_configFile, JsonSerializer.SerializeToUtf8Bytes(new Config(folder)));
            (_custom, _folder) = (folder, null);
            _sessions.Clear();
            LocateFolder();
            return null;
        }
        finally { _lock.Release(); }
    }

    public async Task<LogPreview> PreviewAsync(GameMode mode, DateTime? since)
    {
        await _lock.WaitAsync();
        try
        {
            Scan();
            var (profile, events) = LatestCharacter(mode, since);
            var known = (await game.LogPositionAsync(mode)).ProfileId;
            var summary = await game.ReadAsync(mode, s => LogImport.Summarise(s.Catalog, events));
            return new LogPreview(profile is not null, known is not null && profile is not null && known != profile, summary,
                events.Count > 0 ? events.Min(e => e.Time) : null, events.Count > 0 ? events.Max(e => e.Time) : null);
        }
        finally { _lock.Release(); }
    }

    /// <returns>Why nothing could be imported, or null on success.</returns>
    public async Task<string?> ImportAsync(GameMode mode, DateTime? since, bool clearTasks)
    {
        await _lock.WaitAsync();
        try
        {
            Scan();
            var (profile, events) = LatestCharacter(mode, since);
            if (profile is null) return "The logs have no character for this mode.";
            await game.UpdateAsync(mode, s =>
            {
                if (clearTasks)
                {
                    s.Player.ClearTasks();
                    // The logs can't bring the story back, so only a different character starts it over.
                    if (s.Player.LogProfileId is { } before && before != profile) s.Player.ClearStory();
                }
                LogImport.Apply(s.Catalog, s.Player, events);
                s.Player.LogProfileId = profile;
                s.Player.LogsAppliedThrough = events.Count > 0 ? events.Max(e => e.Time) : since ?? DateTime.MinValue;
            });
            await RefreshTrackingAsync();
            Status = Status with { Problem = null };
            return null;
        }
        finally { _lock.Release(); }
    }

    /// <returns>Something the player should act on, or null.</returns>
    private async Task<string?> FollowAsync()
    {
        string? problem = null;
        LocateFolder();
        await RefreshTrackingAsync();
        if (Status.Tracking.Count == 0) return null; // Read nothing until the player has chosen to import.
        Scan();
        foreach (var mode in Status.Tracking)
        {
            var (profile, through) = await game.LogPositionAsync(mode);
            if (LatestCharacter(mode, null).ProfileId is { } latest && latest != profile)
                problem = $"The logs show a new {mode} character. Import again in Settings to follow it.";
            var fresh = _sessions.Values.SelectMany(s => s.Log.Events)
                .Where(e => e.Mode == mode && e.ProfileId == profile && e.Time > through).OrderBy(e => e.Time).ToList();
            if (fresh.Count == 0) continue;
            string? update = null;
            await game.UpdateAsync(mode, s =>
            {
                LogImport.Apply(s.Catalog, s.Player, fresh);
                s.Player.LogsAppliedThrough = fresh[^1].Time;
                if (fresh.LastOrDefault(e => s.Catalog.Tasks.ContainsKey(e.TaskId)) is { } last)
                    update = $"Task {last.Kind.ToString().ToLowerInvariant()}: {s.Catalog.Tasks[last.TaskId].Name}";
            });
            if (update is not null) Status = Status with { Revision = Status.Revision + 1, LastUpdate = update };
        }
        return problem;
    }

    private void LocateFolder()
    {
        if (_folder is null || !Directory.Exists(_folder))
            _folder = _custom is not null ? Directory.Exists(_custom) ? _custom : null : LogFolderLocator.Find();
        if (Status.Folder != _folder || Status.CustomFolder != _custom) Status = Status with { Folder = _folder, CustomFolder = _custom };
    }

    private async Task RefreshTrackingAsync()
    {
        var tracking = new List<GameMode>();
        foreach (var mode in Enum.GetValues<GameMode>())
            if ((await game.LogPositionAsync(mode)).Through is not null) tracking.Add(mode);
        Status = Status with { Tracking = tracking };
    }

    /// <summary>Reads sessions that are new or have grown. Only the newest one can still be changing.</summary>
    private void Scan()
    {
        if (_folder is null) return;
        var folders = GameLogs.SessionFolders(_folder);
        for (var i = 0; i < folders.Count; i++)
        {
            var seen = _sessions.TryGetValue(folders[i], out var cached);
            if (seen && i < folders.Count - 2) continue;
            var size = GameLogs.RelevantFiles(folders[i]).Sum(f => f.Length);
            if (!seen || cached.Size != size) _sessions[folders[i]] = (size, GameLogs.ReadSession(folders[i]));
        }
    }

    private (string? ProfileId, List<TaskEvent> Events) LatestCharacter(GameMode mode, DateTime? since)
    {
        var profile = _sessions.Values.SelectMany(s => s.Log.Characters).Where(c => c.Mode == mode).MaxBy(c => c.Time)?.ProfileId;
        return (profile, _sessions.Values.SelectMany(s => s.Log.Events)
            .Where(e => e.Mode == mode && e.ProfileId == profile && (since is null || e.Time >= since)).OrderBy(e => e.Time).ToList());
    }
}
