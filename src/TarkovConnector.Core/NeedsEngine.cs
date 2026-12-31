namespace TarkovConnector.Core;

public enum NeedKind { Task, Key, Hideout, Story }

/// <summary>Whether something can be worked on, from most to least available.</summary>
public enum Gate
{
    /// <summary>The player told us it is started.</summary>
    Active,
    /// <summary>Every requirement is met.</summary>
    Open,
    /// <summary>Everything we can check is met, but it has a requirement we can't check.</summary>
    Unknown,
    Locked,
}

/// <summary>One thing that wants items: a task objective, a story step, a door key, or a hideout upgrade.</summary>
/// <param name="ItemIds">Any of these items satisfies the need.</param>
public sealed record Need(
    NeedKind Kind, string SourceId, string Source, string Detail, IReadOnlyList<string> ItemIds,
    int Count, bool FoundInRaid, Gate Gate)
{
    public bool Now => Gate is Gate.Active or Gate.Open;

    /// <summary>How many are still missing after setting aside what is in the stash.</summary>
    public int Missing { get; set; } = Count;
    /// <summary>Stash items set aside for this need.</summary>
    public Dictionary<string, StashCount> Held { get; } = [];
    /// <summary>The task objective or story step, and what kind it is; null for keys and the hideout.</summary>
    public TaskObjective? Objective { get; init; }
}

public sealed class NeedsReport
{
    public required IReadOnlyList<Need> Needs { get; init; }
    /// <summary>How many of each stash item are set aside for needs.</summary>
    public required IReadOnlyDictionary<string, StashCount> Reserved { get; init; }
    private ILookup<string, Need>? _byItem;

    public IEnumerable<Need> For(string itemId) =>
        (_byItem ??= Needs.SelectMany(n => n.ItemIds.Distinct().Select(i => (i, n))).ToLookup(x => x.i, x => x.n))[itemId];
}

public static class NeedsEngine
{
    // findItem is handled separately: it nearly always pairs with a giveItem for the same items.
    // sellItem objectives accept almost anything, so they never make a specific item worth keeping.
    private static readonly HashSet<string> ConsumingObjectives = ["giveItem", "plantItem", "mark", "useItem", "buildWeapon"];

    public static NeedsReport Build(Catalog catalog, PlayerState player, Func<Item, double> value)
    {
        var needs = TaskNeeds(catalog, player).Concat(Story.Needs(catalog, player)).Concat(HideoutNeeds(catalog, player))
            .OrderBy(n => n.Gate)
            .ThenByDescending(n => n.FoundInRaid)
            .ThenBy(n => n.ItemIds.Count)
            .ToList();
        return new NeedsReport { Needs = needs, Reserved = Allocate(catalog, player, needs, value) };
    }

    public static bool IsRelevant(PlayerState player, GameTask task) =>
        !player.CompletedTasks.Contains(task.Id) && !player.FailedTasks.Contains(task.Id)
        && (player.Faction is null || task.Faction == "Any" || task.Faction.Equals(player.Faction, StringComparison.OrdinalIgnoreCase));

    /// <summary>How available an unfinished task is to this player.</summary>
    public static Gate GateFor(Catalog catalog, PlayerState player, GameTask task) => GateFor(catalog, player, task, []);

    private static Gate GateFor(Catalog catalog, PlayerState player, GameTask task, HashSet<string> visiting)
    {
        if (player.ActiveTasks.Contains(task.Id)) return Gate.Active;
        if (player.Level < task.MinPlayerLevel
            || task.TraderLevels.Any(r => player.TraderLevels.GetValueOrDefault(r.TraderId, 1) < r.Level)
            || !visiting.Add(task.Id)) return Gate.Locked;
        var gate = task.HasUnverifiedGate ? Gate.Unknown : Gate.Open;
        foreach (var p in task.Prerequisites)
        {
            var before = PrerequisiteGate(catalog, player, p, visiting);
            if (before > gate) gate = before;
        }
        visiting.Remove(task.Id);
        return gate;
    }

    private static Gate PrerequisiteGate(Catalog catalog, PlayerState player, TaskPrerequisite p, HashSet<string> visiting)
    {
        if (p.Statuses.Contains("complete") && player.CompletedTasks.Contains(p.TaskId)) return Gate.Open;
        if (p.Statuses.Contains("failed") && player.FailedTasks.Contains(p.TaskId)) return Gate.Open;
        if (!p.Statuses.Contains("active")) return Gate.Locked;
        if (player.CompletedTasks.Contains(p.TaskId)) return Gate.Open;
        return catalog.Tasks.TryGetValue(p.TaskId, out var t) && IsRelevant(player, t) ? GateFor(catalog, player, t, visiting) : Gate.Locked;
    }

    private static IEnumerable<Need> TaskNeeds(Catalog catalog, PlayerState player)
    {
        foreach (var task in catalog.Tasks.Values.Where(t => IsRelevant(player, t)))
        {
            var gate = GateFor(catalog, player, task);
            var handIns = task.Objectives.Where(o => o.Type == "giveItem").ToList();
            foreach (var o in task.Objectives.Where(o => !o.Optional && o.ItemIds.Count > 0))
            {
                var unpairedFind = o.Type == "findItem" && !handIns.Any(h => h.ItemIds.ToHashSet().SetEquals(o.ItemIds));
                if (!ConsumingObjectives.Contains(o.Type) && !unpairedFind) continue;
                var left = o.Count - player.ObjectiveProgress.GetValueOrDefault(o.Id);
                if (left > 0 && !o.ItemIds.All(Catalog.CurrencyIds.Contains))
                    yield return new Need(NeedKind.Task, task.Id, task.Name, o.Description, o.ItemIds, left, o.FoundInRaid, gate) { Objective = o };
            }
            foreach (var group in task.NeededKeys.Where(k => k.Keys.Count > 0))
                yield return new Need(NeedKind.Key, task.Id, task.Name, "Key for this task", group.Keys, 1, false, gate);
        }
    }

    private static IEnumerable<Need> HideoutNeeds(Catalog catalog, PlayerState player)
    {
        foreach (var station in catalog.Stations.Values)
        {
            if (player.RefsBuilders && station.NormalizedName != "stash") continue;
            var current = player.HideoutLevels.GetValueOrDefault(station.Id);
            foreach (var level in station.Levels.Where(l => l.Level > current))
            {
                var open = level.Level == current + 1
                    && level.Stations.All(r => player.HideoutLevels.GetValueOrDefault(r.StationId) >= r.Level);
                foreach (var i in level.Items.Where(i => !Catalog.CurrencyIds.Contains(i.ItemId)))
                    yield return new Need(NeedKind.Hideout, station.Id, $"{station.Name} {level.Level}", "Hideout upgrade",
                        [i.ItemId], i.Count, i.FoundInRaid, open ? Gate.Open : Gate.Locked);
            }
        }
    }

    /// <summary>Sets stash items aside for needs in priority order, spending the least valuable suitable items first.</summary>
    private static Dictionary<string, StashCount> Allocate(Catalog catalog, PlayerState player, List<Need> needs, Func<Item, double> value)
    {
        var free = player.Stash.Where(s => catalog.Items.ContainsKey(s.Key)).ToDictionary(s => s.Key, s => s.Value);
        var worth = free.Keys.ToDictionary(id => id, id => value(catalog.Items[id]));
        var reserved = new Dictionary<string, StashCount>();
        // A key opens the door for every task that needs it, so one copy covers them all.
        var heldKeys = new HashSet<string>();
        foreach (var need in needs)
        {
            if (need.Kind == NeedKind.Key && need.ItemIds.FirstOrDefault(heldKeys.Contains) is { } key)
            {
                need.Missing = 0;
                need.Held[key] = new StashCount(0, 1);
                continue;
            }
            foreach (var id in need.ItemIds.Distinct().Where(free.ContainsKey).OrderBy(id => worth[id]))
            {
                if (need.Missing == 0) break;
                var have = free[id];
                // Keep found-in-raid copies for the needs that insist on them.
                var other = need.FoundInRaid ? 0 : Math.Min(have.Other, need.Missing);
                var fir = Math.Min(have.FoundInRaid, need.Missing - other);
                if (other + fir == 0) continue;
                need.Missing -= other + fir;
                need.Held[id] = new StashCount(fir, other);
                free[id] = new StashCount(have.FoundInRaid - fir, have.Other - other);
                var r = reserved.GetValueOrDefault(id, new StashCount(0, 0));
                reserved[id] = new StashCount(r.FoundInRaid + fir, r.Other + other);
                if (need.Kind == NeedKind.Key) heldKeys.Add(id);
            }
        }
        return reserved;
    }
}
