using System.Text.Json;

namespace TarkovConnector.Core;

/// <param name="Type">"giveItem" is handed over, "useItem" is used up or taken along, "key" opens a door.</param>
/// <param name="Items">Any of these will do.</param>
public sealed record StoryNeed(string Type, int Count, bool FoundInRaid, IReadOnlyList<string> Items);
/// <param name="Depth">0 for a main step, more for a step that is part of the one above it.</param>
public sealed record StoryStep(string Id, string Text, bool Optional = false, int Depth = 0, StoryNeed? Need = null);
/// <param name="Conditional">True if it only applies to players who made a certain choice.</param>
public sealed record StoryPart(string? Title, bool Conditional, IReadOnlyList<StoryStep> Steps)
{
    public string Id => Steps[0].Id;
}
public sealed record StoryChapter(string Id, string Name, string Start, string Wiki, IReadOnlyList<StoryPart> Parts);

public enum ChapterStatus { NotStarted, Started, Finished }

/// <summary>
/// The story chapters. tarkov.dev doesn't have them, so they come with the app, adapted from the game's wiki.
/// The game's logs don't mention story progress either, so the player marks it.
/// </summary>
public static class Story
{
    private sealed record File(string Notice, IReadOnlyList<StoryChapter> Chapters);
    private static readonly Lazy<IReadOnlyList<StoryChapter>> All = new(() =>
    {
        using var stream = typeof(Story).Assembly.GetManifestResourceStream("story.json")!;
        return JsonSerializer.Deserialize<File>(stream, JsonSerializerOptions.Web)!.Chapters;
    });
    public static IReadOnlyList<StoryChapter> Chapters => All.Value;

    public static ChapterStatus StatusOf(PlayerState player, StoryChapter chapter) =>
        player.StoryFinished.Contains(chapter.Id) ? ChapterStatus.Finished
        : player.StoryStarted.Contains(chapter.Id) ? ChapterStatus.Started : ChapterStatus.NotStarted;

    public static bool IsDone(PlayerState player, StoryStep step) => player.StoryDone.Contains(step.Id)
        || (step.Need is { Type: "giveItem" } need && player.ObjectiveProgress.GetValueOrDefault(step.Id) >= need.Count);

    /// <summary>The steps on the player's own path, in order.</summary>
    public static IReadOnlyList<StoryStep> StepsFor(PlayerState player, StoryChapter chapter) =>
        [.. chapter.Parts.Where(p => !p.Conditional || player.StoryPaths.Contains(p.Id)).SelectMany(p => p.Steps)];

    public static IEnumerable<Need> Needs(Catalog catalog, PlayerState player)
    {
        foreach (var chapter in catalog.Story)
        {
            var status = StatusOf(player, chapter);
            if (status == ChapterStatus.Finished) continue;
            var steps = StepsFor(player, chapter);
            for (var i = 0; i < steps.Count; i++)
            {
                if (steps[i] is not { Need: { } need } step || IsDone(player, step)) continue;
                var items = need.Items.Where(catalog.Items.ContainsKey).ToList();
                var left = need.Count - (need.Type == "giveItem" ? player.ObjectiveProgress.GetValueOrDefault(step.Id) : 0);
                if (items.Count == 0 || left <= 0) continue;
                // Hand-ins that follow each other are open together, so they don't hold each other up.
                var reached = status == ChapterStatus.Started && !Before(steps, i).Any(s => !s.Optional && s.Need?.Type != "giveItem" && !IsDone(player, s));
                yield return new Need(need.Type == "key" ? NeedKind.Key : NeedKind.Story, chapter.Id, chapter.Name, step.Text, items, left, need.FoundInRaid,
                    reached ? Gate.Active : Gate.Locked)
                { Objective = need.Type == "key" ? null : new TaskObjective(step.Id, need.Type, step.Text, need.Count, step.Optional, need.FoundInRaid, items) };
            }
        }
    }

    /// <summary>Earlier steps, except those this one is a part of: they are finished by doing it.</summary>
    private static IEnumerable<StoryStep> Before(IReadOnlyList<StoryStep> steps, int index)
    {
        var depth = steps[index].Depth;
        for (var i = index - 1; i >= 0; i--)
        {
            if (steps[i].Depth < depth) { depth = steps[i].Depth; continue; }
            yield return steps[i];
        }
    }

    /// <summary>Marks a step, and with <paramref name="through"/> also everything before it on the player's path.</summary>
    /// <returns>False if there is no such step.</returns>
    public static bool Mark(Catalog catalog, PlayerState player, string stepId, bool done, bool through)
    {
        if (catalog.Story.FirstOrDefault(c => c.Parts.Any(p => p.Steps.Any(s => s.Id == stepId))) is not { } chapter) return false;
        // Marking a step in a branch means the player is on it.
        var part = chapter.Parts.First(p => p.Steps.Any(s => s.Id == stepId));
        if (done && part.Conditional) player.StoryPaths.Add(part.Id);
        if (done) player.StoryStarted.Add(chapter.Id);
        else
        {
            player.StoryDone.Remove(stepId);
            player.ObjectiveProgress.Remove(stepId);
            player.StoryFinished.Remove(chapter.Id);
            return true;
        }
        player.StoryDone.Add(stepId);
        var steps = StepsFor(player, chapter);
        if (through) foreach (var step in Before(steps, steps.TakeWhile(s => s.Id != stepId).Count())) player.StoryDone.Add(step.Id);
        return true;
    }

    /// <returns>False if there is no such chapter.</returns>
    public static bool SetStatus(Catalog catalog, PlayerState player, string chapterId, ChapterStatus status)
    {
        if (catalog.Story.FirstOrDefault(c => c.Id == chapterId) is not { } chapter) return false;
        player.StoryStarted.Remove(chapterId);
        player.StoryFinished.Remove(chapterId);
        if (status == ChapterStatus.Started) player.StoryStarted.Add(chapterId);
        if (status == ChapterStatus.Finished) player.StoryFinished.Add(chapterId);
        if (status == ChapterStatus.NotStarted)
            foreach (var part in chapter.Parts)
            {
                player.StoryPaths.Remove(part.Id);
                foreach (var step in part.Steps) { player.StoryDone.Remove(step.Id); player.ObjectiveProgress.Remove(step.Id); }
            }
        return true;
    }
}
