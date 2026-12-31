using TarkovConnector.Core;
using static TarkovConnector.Tests.TestData;

namespace TarkovConnector.Tests;

public class StoryTests
{
    private static StoryStep Give(string id, string item, int count, int depth = 0) => new(id, id, Depth: depth, Need: new("giveItem", count, true, [item]));
    private static readonly StoryChapter Plane = new("plane", "Plane", "", "",
    [
        new(null, false, [new("find", "Find it"), new("hint", "Hint", Optional: true), Give("story-a", "bolt", 2), Give("story-b", "nut", 1), new("report", "Report")]),
        new("If you kept it", true, [Give("story-c", "coin", 40)]),
        new("Then", false, [new("access", "Get access"), Give("story-d", "bolt", 1, depth: 1), new("open", "Open", Need: new("key", 1, false, ["key"]))]),
    ]);
    private static readonly Catalog Game = new()
    {
        Items = new[] { Item("bolt"), Item("nut"), Item("coin"), Item("key") }.ToDictionary(i => i.Id), Tasks = new Dictionary<string, GameTask>(),
        Stations = new Dictionary<string, Station>(), Traders = new Dictionary<string, Trader>(), Flea = new(true, 15, .05, .05, "RUB", 1), Story = [Plane],
    };
    private static string Gates(PlayerState p) => string.Join(' ', Story.Needs(Game, p).Select(n => $"{n.Detail}:{n.Gate}"));

    [Fact]
    public void Items_are_needed_now_once_the_steps_before_them_are_done()
    {
        var p = new PlayerState();
        Assert.Equal("story-a:Locked story-b:Locked story-d:Locked Open:Locked", Gates(p));
        Assert.True(Story.Mark(Game, p, "find", true, false));
        Assert.Equal("story-a:Active story-b:Active story-d:Locked Open:Locked", Gates(p));
        // The step it belongs to doesn't hold it up, but earlier ones do.
        Story.Mark(Game, p, "report", true, false);
        Assert.Equal("story-a:Active story-b:Active story-d:Active Open:Locked", Gates(p));
        Story.SetStatus(Game, p, "plane", ChapterStatus.Finished);
        Assert.Equal("", Gates(p));
    }

    [Fact]
    public void A_branch_only_counts_when_chosen()
    {
        var p = new PlayerState { Stash = { ["coin"] = new(50, 0) } };
        Assert.Equal(50, new Advisor(Game, p, Now).ForStash().Single().Spare);
        p.StoryPaths.Add("story-c");
        Assert.Equal(10, new Advisor(Game, p, Now).ForStash().Single().Spare);
    }

    [Fact]
    public void Done_up_to_here_marks_what_came_before_on_your_path()
    {
        var p = new PlayerState();
        Story.Mark(Game, p, "story-d", true, through: true);
        Assert.Equal(["find", "hint", "report", "story-a", "story-b", "story-d"], p.StoryDone.Order(StringComparer.Ordinal));
        Assert.Equal(ChapterStatus.Started, Story.StatusOf(p, Plane));
        Story.Mark(Game, p, "find", false, false);
        Assert.DoesNotContain("find", p.StoryDone);
        Story.SetStatus(Game, p, "plane", ChapterStatus.NotStarted);
        Assert.Empty(p.StoryDone);
        Assert.False(Story.Mark(Game, p, "nonsense", true, true));
    }

    [Fact]
    public void Handing_in_finishes_the_step()
    {
        var p = new PlayerState { StoryDone = ["find"], StoryStarted = ["plane"], Stash = { ["bolt"] = new(3, 0) } };
        var need = new Advisor(Game, p, Now).Needs.Needs.First(n => n.Objective?.Id == "story-a");
        Assert.True(StashLists.HandIn(Game, p, "story-a", need.Held));
        Assert.True(Story.IsDone(p, Plane.Parts[0].Steps[2]));
        Assert.Equal(1, p.Stash["bolt"].Total);
        Assert.False(StashLists.HandIn(Game, p, "story-a", new Dictionary<string, StashCount> { ["bolt"] = new(1, 0) }));
    }

    [Fact]
    public void Clearing_tasks_keeps_the_story()
    {
        var p = new PlayerState { StoryDone = ["find"], ObjectiveProgress = { ["story-a"] = 1, ["task"] = 1 } };
        p.ClearTasks();
        Assert.Equal(["story-a"], p.ObjectiveProgress.Keys);
        p.ClearStory();
        Assert.Empty(p.ObjectiveProgress);
        Assert.Empty(p.StoryDone);
    }

    [Fact]
    public void Bundled_chapters_are_complete()
    {
        Assert.Equal(10, Story.Chapters.Count);
        var steps = Story.Chapters.SelectMany(c => c.Parts).SelectMany(p => p.Steps).ToList();
        Assert.Equal(steps.Count, steps.Select(s => s.Id).Distinct().Count());
        Assert.All(steps, s => Assert.StartsWith("story-", s.Id));
        Assert.All(steps.Where(s => s.Need is not null), s => Assert.True(s.Need is { Count: > 0, Items.Count: > 0, Type: "giveItem" or "useItem" or "key" }));
    }
}
