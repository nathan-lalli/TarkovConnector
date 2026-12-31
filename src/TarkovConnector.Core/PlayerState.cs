using System.Text.Json;
using System.Text.Json.Serialization;

namespace TarkovConnector.Core;

public sealed record StashCount(int FoundInRaid, int Other)
{
    [JsonIgnore] public int Total => FoundInRaid + Other;
}

/// <summary>Everything we know about the player's character in one game mode.</summary>
public sealed class PlayerState
{
    public int Level { get; set; } = 1;
    /// <summary>"USEC" or "BEAR"; null keeps both factions' tasks.</summary>
    public string? Faction { get; set; }
    /// <summary>Whether the player can currently list on the flea market.</summary>
    public bool FleaOpen { get; set; }
    /// <summary>Season perk: hideout modules other than the stash cost GP coins and medals instead of items.</summary>
    public bool RefsBuilders { get; set; }
    /// <summary>Loot worth less than this many roubles per slot is reported as not worth taking.</summary>
    public int MinValuePerSlot { get; set; } = 10_000;
    /// <summary>Tasks known to be started. Overrides anything we would work out from their requirements.</summary>
    public HashSet<string> ActiveTasks { get; set; } = [];
    public HashSet<string> CompletedTasks { get; set; } = [];
    public HashSet<string> FailedTasks { get; set; } = [];
    /// <summary>Amount already handed in, by task objective ID.</summary>
    public Dictionary<string, int> ObjectiveProgress { get; set; } = [];
    /// <summary>Story chapters by ID. The player marks these: the game's logs don't mention them.</summary>
    public HashSet<string> StoryStarted { get; set; } = [];
    public HashSet<string> StoryFinished { get; set; } = [];
    /// <summary>Story steps marked done, by ID.</summary>
    public HashSet<string> StoryDone { get; set; } = [];
    /// <summary>Branches of the story the player is on, by <see cref="StoryPart.Id"/>.</summary>
    public HashSet<string> StoryPaths { get; set; } = [];
    /// <summary>Loyalty level by trader ID; traders not listed are level 1.</summary>
    public Dictionary<string, int> TraderLevels { get; set; } = [];
    public Dictionary<string, int> HideoutLevels { get; set; } = [];
    public Dictionary<string, StashCount> Stash { get; set; } = [];
    /// <summary>Kinds of spare items to offer for sale. Things used in raids are left out until the player asks for them.</summary>
    public HashSet<ItemKind> SellKinds { get; set; } = [ItemKind.Loot];
    /// <summary>Items never offered for sale, even when spare.</summary>
    public HashSet<string> NeverSell { get; set; } = [];
    /// <summary>Game log entries up to this time are already applied. Null until the first import.</summary>
    public DateTime? LogsAppliedThrough { get; set; }
    /// <summary>The character those log entries belong to.</summary>
    public string? LogProfileId { get; set; }

    public void ClearTasks()
    {
        ActiveTasks.Clear();
        CompletedTasks.Clear();
        FailedTasks.Clear();
        // Amounts handed in for the story aren't tasks, so they stay.
        foreach (var id in ObjectiveProgress.Keys.Where(k => !k.StartsWith("story-", StringComparison.Ordinal)).ToList()) ObjectiveProgress.Remove(id);
    }

    public void ClearStory()
    {
        StoryStarted.Clear();
        StoryFinished.Clear();
        StoryDone.Clear();
        StoryPaths.Clear();
        foreach (var id in ObjectiveProgress.Keys.Where(k => k.StartsWith("story-", StringComparison.Ordinal)).ToList()) ObjectiveProgress.Remove(id);
    }

    /// <summary>Marks a task complete along with every task that must have been completed before it.</summary>
    public void CompleteTask(Catalog catalog, string taskId)
    {
        var pending = new Stack<string>([taskId]);
        while (pending.TryPop(out var id))
        {
            if (!catalog.Tasks.TryGetValue(id, out var task) || !CompletedTasks.Add(id)) continue;
            FailedTasks.Remove(id);
            ActiveTasks.Remove(id);
            foreach (var p in task.Prerequisites.Where(p => p.Statuses.SetEquals(["complete"]))) pending.Push(p.TaskId);
        }
    }

    /// <summary>Marks a task started, which means everything required before it is complete.</summary>
    public void StartTask(Catalog catalog, string taskId)
    {
        ReopenTask(catalog, taskId);
        foreach (var p in catalog.Tasks[taskId].Prerequisites.Where(p => p.Statuses.SetEquals(["complete"])))
            CompleteTask(catalog, p.TaskId);
        ActiveTasks.Add(taskId);
    }

    /// <summary>Marks a task incomplete along with every completed task that depended on it.</summary>
    public void ReopenTask(Catalog catalog, string taskId)
    {
        FailedTasks.Remove(taskId);
        ActiveTasks.Remove(taskId);
        var pending = new Stack<string>([taskId]);
        while (pending.TryPop(out var id))
        {
            if (!CompletedTasks.Remove(id)) continue;
            foreach (var t in catalog.Tasks.Values)
                if (t.Prerequisites.Any(p => p.TaskId == id && p.Statuses.SetEquals(["complete"])))
                {
                    ActiveTasks.Remove(t.Id);
                    pending.Push(t.Id);
                }
        }
    }
}

public sealed class PlayerStateStore(string directory)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private string FileFor(GameMode mode) => Path.Combine(directory, $"player-{mode.Slug()}.json");

    public PlayerState Load(GameMode mode)
    {
        var file = FileFor(mode);
        if (File.Exists(file))
            return JsonSerializer.Deserialize<PlayerState>(File.ReadAllBytes(file), Options)
                ?? throw new InvalidDataException($"{file} is empty.");
        // The Season 2 flea market starts locked behind a community task.
        return new PlayerState { FleaOpen = mode != GameMode.Seasonal };
    }

    public async Task SaveAsync(GameMode mode, PlayerState state)
    {
        Directory.CreateDirectory(directory);
        await AtomicFile.WriteAsync(FileFor(mode), JsonSerializer.SerializeToUtf8Bytes(state, Options));
    }
}
