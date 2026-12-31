using System.Diagnostics;
using System.Net;
using System.Text.Json.Serialization;
using TarkovConnector.App;
using TarkovConnector.Core;

// Anchor to the program folder so it also works when started from a shortcut.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null,
});
var dataDirectory = Environment.GetEnvironmentVariable("TARKOV_CONNECTOR_DATA")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TarkovConnector");

var phoneEndpoint = new PhoneEndpointConfiguration();
((IConfigurationBuilder)builder.Configuration).Add(phoneEndpoint);
var phone = new PhoneAccess(dataDirectory, phoneEndpoint);
builder.Services.AddSingleton<LiveFeed>();
builder.Services.AddSingleton<StashScan>();

var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(60) };
http.DefaultRequestHeaders.UserAgent.ParseAdd("eft-companion/1.0");
builder.Services.AddSingleton(new TarkovDevClient(http, Path.Combine(dataDirectory, "cache")));
builder.Services.AddSingleton(new PlayerStateStore(dataDirectory));
builder.Services.AddSingleton<GameService>();
builder.Services.AddSingleton(s => new LogTracker(s.GetRequiredService<GameService>(), dataDirectory, s.GetRequiredService<ILogger<LogTracker>>()));
builder.Services.AddHostedService(s => s.GetRequiredService<LogTracker>());
builder.Services.AddSingleton(new ItemImages(http, Path.Combine(dataDirectory, "images")));
builder.Services.AddSingleton(s => new Overlay(s.GetRequiredService<LiveFeed>(), s.GetRequiredService<GameService>(), dataDirectory, s.GetRequiredService<ILogger<Overlay>>()));
builder.Services.AddHostedService(s => s.GetRequiredService<Overlay>());
builder.Services.AddSingleton(s => new ItemScanner(s.GetRequiredService<GameService>(), s.GetRequiredService<ItemImages>(),
    s.GetRequiredService<LiveFeed>(), s.GetRequiredService<StashScan>(), s.GetRequiredService<Overlay>(), dataDirectory, s.GetRequiredService<ILogger<ItemScanner>>()));
builder.Services.AddHostedService(s => s.GetRequiredService<ItemScanner>());
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();
app.Use(next => context => phone.GuardAsync(context, next));
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });

// Changes must be JSON PUTs: browsers won't let other websites send those here without permission.
var api = app.MapGroup("/api/{mode}");

api.MapGet("/overview", (GameMode mode, GameService game) => game.ReadAsync(mode, s => new
{
    s.CheckedAt, s.Offline, s.Catalog.Flea, Settings = Settings.From(s.Player),
    Traders = s.Catalog.Traders.Values.Where(t => t.MaxLevel > 1).OrderBy(t => t.Name, StringComparer.Ordinal)
        .Select(t => new { t.Id, t.Name, t.MaxLevel, Level = s.Player.TraderLevels.GetValueOrDefault(t.Id, 1) }),
}));
api.MapPut("/settings", async (GameMode mode, Settings settings, GameService game) =>
{
    if (settings.Level is < 1 or > 79 || settings.MinValuePerSlot < 0 || settings.Faction is not (null or "USEC" or "BEAR"))
        return Results.BadRequest("Level must be 1-79, the minimum value can't be negative, and faction must be USEC or BEAR.");
    await game.UpdateAsync(mode, s => settings.ApplyTo(s.Player));
    return Results.NoContent();
});

api.MapGet("/search", (GameMode mode, string? q, GameService game) => game.ReadAsync(mode, s =>
    s.Catalog.Search(q ?? "").Select(Views.Brief).ToList()));
api.MapGet("/items/{id}", (GameMode mode, string id, bool? fir, GameService game) => game.ReadAsync(mode, s =>
    s.Catalog.Items.TryGetValue(id, out var item) ? Results.Ok(Views.Advice(s.Advisor().ForItem(item, fir ?? true))) : Results.NotFound()));

api.MapGet("/needs", (GameMode mode, GameService game) => game.ReadAsync(mode, s => s.Advisor().Needs.Needs
    .Where(n => n.Missing > 0).Select(n => Views.NeedRow(n, s.Catalog)).ToList()));

api.MapGet("/stash", (GameMode mode, GameService game) => game.ReadAsync(mode, s => s.Advisor().ForStash().Select(a => new
{
    Item = Views.Brief(a.Item), a.Owned, a.Reserved, a.Spare, a.Sell.Best, a.SpareValue,
}).ToList()));
api.MapPut("/stash/{id}", async (GameMode mode, string id, StashCount count, GameService game) =>
{
    if (count.FoundInRaid < 0 || count.Other < 0) return Results.BadRequest("Counts can't be negative.");
    var known = false;
    await game.UpdateAsync(mode, s =>
    {
        if (!(known = s.Catalog.Items.ContainsKey(id))) return;
        if (count.Total == 0) s.Player.Stash.Remove(id); else s.Player.Stash[id] = count;
    });
    return known ? Results.NoContent() : Results.NotFound();
});

// These two refresh themselves in the browser: "seen" is the version it already shows.
api.MapGet("/sell", (GameMode mode, string? seen, GameService game, LiveFeed feed, StashScan stash) => ListAsync(mode, seen, game, feed, stash, (s, advisor) =>
{
    var list = StashLists.ForSale(s.Player, advisor.ForStash());
    return new
    {
        list.Kinds, Unsellable = list.Unsellable.Select(u => new { Item = Views.Brief(u.Item), u.Count }), Kept = list.Kept.Select(Views.Brief), HasStash = s.Player.Stash.Count > 0,
        Groups = list.Groups.Select(g => new { g.Where, g.Total, Rows = g.Rows.Select(r => new { Item = Views.Brief(r.Item), r.Count, r.Best, r.Total }) }),
    };
}));
api.MapGet("/hand-ins", (GameMode mode, string? seen, GameService game, LiveFeed feed, StashScan stash) => ListAsync(mode, seen, game, feed, stash, (s, advisor) => new
{
    HasStash = s.Player.Stash.Count > 0,
    Rows = advisor.Needs.Needs.Where(n => n.Now && n.Kind != NeedKind.Hideout).Select(n => new
    {
        Need = Views.NeedRow(n, s.Catalog), Trader = s.Catalog.Tasks.TryGetValue(n.SourceId, out var task) ? task.TraderName : "Story",
        ObjectiveId = n.Objective?.Id, HandIn = n.Objective?.Type is "giveItem",
        Held = n.Held.Select(h => new { Item = Views.Brief(s.Catalog.Items[h.Key]), Count = h.Value }),
    }),
}));
api.MapPut("/sold", async (GameMode mode, StashItems sold, GameService game) =>
{
    var done = false;
    await game.UpdateAsync(mode, s => done = StashLists.Remove(s.Player, sold.Items));
    return done ? Results.NoContent() : Results.Conflict("Your stash list has changed. Check the list and try again.");
});
api.MapPut("/hand-ins/{id}", async (GameMode mode, string id, StashItems given, GameService game) =>
{
    var done = false;
    await game.UpdateAsync(mode, s => done = StashLists.HandIn(s.Catalog, s.Player, id, given.Items));
    return done ? Results.NoContent() : Results.Conflict("Your stash list or task has changed. Check the list and try again.");
});
api.MapPut("/sell/kinds/{kind}", async (GameMode mode, ItemKind kind, SellChange change, GameService game) =>
{
    if (!Enum.IsDefined(kind)) return Results.NotFound();
    await game.UpdateAsync(mode, s => { if (change.Sell) s.Player.SellKinds.Add(kind); else s.Player.SellKinds.Remove(kind); });
    return Results.NoContent();
});
api.MapPut("/sell/items/{id}", async (GameMode mode, string id, SellChange change, GameService game) =>
{
    var known = false;
    await game.UpdateAsync(mode, s =>
    {
        if (!(known = s.Catalog.Items.ContainsKey(id))) return;
        if (change.Sell) s.Player.NeverSell.Remove(id); else s.Player.NeverSell.Add(id);
    });
    return known ? Results.NoContent() : Results.NotFound();
});

api.MapGet("/tasks", (GameMode mode, GameService game) => game.ReadAsync(mode, s => s.Catalog.Tasks.Values
    .Where(t => s.Player.Faction is null || t.Faction == "Any" || t.Faction == s.Player.Faction)
    .OrderBy(t => t.TraderName, StringComparer.Ordinal).ThenBy(t => t.MinPlayerLevel).ThenBy(t => t.Name, StringComparer.Ordinal)
    .Select(t => new
    {
        t.Id, t.Name, t.TraderName, t.MinPlayerLevel, t.Kappa,
        Status = s.Player.CompletedTasks.Contains(t.Id) ? "Complete" : s.Player.FailedTasks.Contains(t.Id) ? "Failed"
            : NeedsEngine.GateFor(s.Catalog, s.Player, t).ToString(),
        Objectives = t.Objectives.Where(o => o.Type == "giveItem").Select(o => new
        {
            o.Id, o.Description, o.Count, o.FoundInRaid, Done = Math.Min(o.Count, s.Player.ObjectiveProgress.GetValueOrDefault(o.Id)),
        }),
    }).ToList()));
api.MapPut("/tasks/{id}", async (GameMode mode, string id, TaskChange change, GameService game) =>
{
    if (change.Status is not ("Active" or "Complete" or "Failed" or "Open")) return Results.BadRequest("Unknown status.");
    var known = false;
    await game.UpdateAsync(mode, s =>
    {
        if (!(known = s.Catalog.Tasks.ContainsKey(id))) return;
        if (change.Status == "Complete") { s.Player.CompleteTask(s.Catalog, id); return; }
        if (change.Status == "Active") { s.Player.StartTask(s.Catalog, id); return; }
        s.Player.ReopenTask(s.Catalog, id);
        if (change.Status == "Failed") s.Player.FailedTasks.Add(id);
    });
    return known ? Results.NoContent() : Results.NotFound();
});
api.MapPut("/objectives/{id}", async (GameMode mode, string id, ObjectiveChange change, GameService game) =>
{
    if (change.Done < 0) return Results.BadRequest("Progress can't be negative.");
    var known = false;
    await game.UpdateAsync(mode, s =>
    {
        if (!(known = s.Catalog.Tasks.Values.Any(t => t.Objectives.Any(o => o.Id == id)) || s.Catalog.Story.Any(c => c.Parts.Any(p => p.Steps.Any(x => x.Id == id))))) return;
        s.Player.ObjectiveProgress[id] = change.Done;
    });
    return known ? Results.NoContent() : Results.NotFound();
});

api.MapGet("/story", (GameMode mode, GameService game) => game.ReadAsync(mode, s => s.Catalog.Story.Select(c =>
{
    var mine = Story.StepsFor(s.Player, c).Where(x => !x.Optional).ToList();
    return new
    {
        c.Id, c.Name, c.Start, c.Wiki, Status = Story.StatusOf(s.Player, c), Total = mine.Count, Done = mine.Count(x => Story.IsDone(s.Player, x)),
        Next = mine.FirstOrDefault(x => !Story.IsDone(s.Player, x))?.Text,
        Parts = c.Parts.Select(p => new
        {
            p.Id, p.Title, p.Conditional, Chosen = !p.Conditional || s.Player.StoryPaths.Contains(p.Id),
            Steps = p.Steps.Select(x => new
            {
                x.Id, x.Text, x.Optional, x.Depth, Done = Story.IsDone(s.Player, x),
                Need = x.Need is not { } need ? null : new
                {
                    need.Type, need.Count, need.FoundInRaid, Alternatives = need.Items.Count, HandedIn = Math.Min(need.Count, s.Player.ObjectiveProgress.GetValueOrDefault(x.Id)),
                    Item = need.Items.Where(s.Catalog.Items.ContainsKey).Select(id => Views.Brief(s.Catalog.Items[id])).FirstOrDefault(),
                    Owned = need.Items.Distinct().Sum(id => s.Player.Stash.GetValueOrDefault(id) is { } have ? need.FoundInRaid ? have.FoundInRaid : have.Total : 0),
                },
            }),
        }),
    };
}).ToList()));
api.MapPut("/story/steps/{id}", (GameMode mode, string id, StepChange change, GameService game) => ChangeStoryAsync(mode, game, s => Story.Mark(s.Catalog, s.Player, id, change.Done, change.Through)));
api.MapPut("/story/chapters/{id}", (GameMode mode, string id, ChapterChange change, GameService game) => ChangeStoryAsync(mode, game, s => Enum.IsDefined(change.Status) && Story.SetStatus(s.Catalog, s.Player, id, change.Status)));
api.MapPut("/story/paths/{id}", (GameMode mode, string id, PathChange change, GameService game) => ChangeStoryAsync(mode, game, s =>
{
    if (!s.Catalog.Story.Any(c => c.Parts.Any(p => p.Conditional && p.Id == id))) return false;
    if (change.Chosen) s.Player.StoryPaths.Add(id); else s.Player.StoryPaths.Remove(id);
    return true;
}));

api.MapGet("/hideout", (GameMode mode, GameService game) => game.ReadAsync(mode, s => s.Catalog.Stations.Values
    .OrderBy(x => x.Name, StringComparer.Ordinal)
    .Select(x => new { x.Id, x.Name, MaxLevel = x.Levels.Count, Level = s.Player.HideoutLevels.GetValueOrDefault(x.Id) }).ToList()));
api.MapPut("/hideout/{id}", async (GameMode mode, string id, LevelChange change, GameService game) =>
{
    var valid = false;
    await game.UpdateAsync(mode, s =>
    {
        if (!(valid = s.Catalog.Stations.TryGetValue(id, out var x) && change.Level >= 0 && change.Level <= x.Levels.Count)) return;
        s.Player.HideoutLevels[id] = change.Level;
    });
    return valid ? Results.NoContent() : Results.BadRequest("Unknown station or level.");
});

api.MapPut("/traders/{id}", async (GameMode mode, string id, LevelChange change, GameService game) =>
{
    var valid = false;
    await game.UpdateAsync(mode, s =>
    {
        if (!(valid = s.Catalog.Traders.TryGetValue(id, out var t) && change.Level >= 1 && change.Level <= t.MaxLevel)) return;
        s.Player.TraderLevels[id] = change.Level;
    });
    return valid ? Results.NoContent() : Results.BadRequest("Unknown trader or level.");
});

api.MapPut("/live/{id}", async (GameMode mode, string id, LiveChange change, GameService game, LiveFeed feed) =>
{
    if (!await game.ReadAsync(mode, s => s.Catalog.Items.ContainsKey(id))) return Results.NotFound();
    feed.Show(new LiveFeed.Entry(mode, id, change.FoundInRaid));
    return Results.NoContent();
});
app.MapGet("/api/live", async (string? seen, GameService game, LiveFeed feed) =>
{
    var state = feed.Current;
    var version = $"{state.Revision}-{game.Revision}";
    if (version == seen) return Results.NoContent();
    var items = new List<object>();
    foreach (var byMode in state.Entries.Select((e, i) => (e, i)).GroupBy(x => x.e.Mode))
        items.AddRange(await game.ReadAsync(byMode.Key, s =>
        {
            var advisor = s.Advisor();
            return byMode.Where(x => s.Catalog.Items.ContainsKey(x.e.ItemId)).Select(x => new
            {
                Order = x.i, x.e.Mode, x.e.FoundInRaid, Advice = Views.Advice(advisor.ForItem(s.Catalog.Items[x.e.ItemId], x.e.FoundInRaid)),
                Maybe = x.e.Maybe?.Where(s.Catalog.Items.ContainsKey).Select(id => Views.Brief(s.Catalog.Items[id])),
            }).ToList();
        }));
    var around = state.Around is not { } near ? null : await game.ReadAsync(near.Mode, s =>
    {
        var advisor = s.Advisor();
        return near.Items.Where(x => s.Catalog.Items.ContainsKey(x.ItemId)).GroupBy(x => x)
            .Select(g => (Count: g.Count(), g.Key.FoundInRaid, Advice: advisor.ForItem(s.Catalog.Items[g.Key.ItemId], g.Key.FoundInRaid)))
            .OrderBy(x => x.Advice.Verdict).ThenByDescending(x => x.Advice.Sell.PerSlot)
            .Select(x => new { x.Count, x.FoundInRaid, Advice = Views.Advice(x.Advice) }).ToList();
    });
    return Results.Ok(new { Version = version, Items = items, Around = around, state.Title, state.Message });
});

var scan = app.MapGroup("/api/scan");
scan.MapGet("", (ItemScanner scanner) => scanner.Status);
scan.MapPut("", async (ScanSettings settings, ItemScanner scanner) =>
    await scanner.SetAsync(settings) is { } problem ? Results.BadRequest(problem) : Results.NoContent());

scan.MapGet("/overlay", (Overlay overlay) => overlay.Status);
scan.MapPut("/overlay", async (OverlaySettings settings, Overlay overlay) =>
    await overlay.SetAsync(settings) is { } problem ? Results.BadRequest(problem) : Results.NoContent());
scan.MapPut("/overlay/example", (OverlayExample _, Overlay overlay) => { overlay.ShowExample(); return Results.NoContent(); });

scan.MapGet("/stash", async (int? seen, StashScan stash, GameService game) =>
{
    var state = stash.Current;
    if (state.Revision == seen) return Results.NoContent();
    return await game.ReadAsync(state.Mode, s =>
    {
        object? Known(string id) => s.Catalog.Items.TryGetValue(id, out var item) ? Views.Brief(item) : null;
        return Results.Ok(new
        {
            state.Revision, state.Mode, state.Pages,
            Items = state.Items.Where(i => s.Catalog.Items.ContainsKey(i.Key)).OrderBy(i => s.Catalog.Items[i.Key].Name, StringComparer.Ordinal)
                .Select(i => new { Item = Known(i.Key), Count = i.Value }),
            Unsure = state.Unsure.Select(q => new { q.Key, q.Tiles, Pictures = q.Pictures.Select(Picture), Candidates = q.Candidates.Select(Known).Where(c => c is not null) }),
            UnreadCounts = state.UnreadCounts.Select(q => new { q.Id, Item = Known(q.ItemId), Picture = Picture(q.Picture) }),
        });
    });
    static string Picture(byte[] png) => "data:image/png;base64," + Convert.ToBase64String(png);
});
scan.MapPut("/stash/answer", async (StashAnswer answer, StashScan stash, GameService game) =>
{
    if (answer.ItemId is { } id && !await game.ReadAsync(stash.Current.Mode, s => s.Catalog.Items.ContainsKey(id))) return Results.NotFound();
    stash.Answer(answer.Key, answer.ItemId);
    return Results.NoContent();
});
scan.MapPut("/stash/count", (StashCountAnswer answer, StashScan stash) =>
{
    if (answer.Count < 0) return Results.BadRequest("Counts can't be negative.");
    stash.AnswerCount(answer.Id, answer.Count);
    return Results.NoContent();
});
scan.MapPut("/stash/clear", (StashClear _, StashScan stash) => { stash.Clear(); return Results.NoContent(); });
scan.MapPut("/stash/save", async (StashSave save, StashScan stash, GameService game) =>
{
    var state = stash.Current;
    // Save exactly what the player was looking at.
    if (state.Revision != save.Revision) return Results.Conflict("The scan changed. Check it again, then save.");
    if (state.Items.Count == 0) return Results.BadRequest("There is nothing to save yet.");
    await game.UpdateAsync(state.Mode, s =>
    {
        if (save.ReplaceAll) s.Player.Stash.Clear();
        foreach (var (id, count) in state.Items) s.Player.Stash[id] = count;
    });
    stash.Clear();
    return Results.NoContent();
});

app.MapGet("/api/phone", () => phone.Status());
app.MapPut("/api/phone", async (PhoneChange change) =>
{
    await phone.SetAsync(change.Enabled, change.NewKey);
    return Results.NoContent();
});

var logs = app.MapGroup("/api/logs");
logs.MapGet("/status", (LogTracker tracker) => tracker.Status);
logs.MapPut("/folder", async (LogFolderChange change, LogTracker tracker) =>
    await tracker.SetFolderAsync(change.Folder) is { } problem ? Results.BadRequest(problem) : Results.NoContent());
logs.MapGet("/preview/{mode}", (GameMode mode, DateTime? since, LogTracker tracker) => tracker.PreviewAsync(mode, since));
logs.MapPut("/import/{mode}", async (GameMode mode, LogImportRequest request, LogTracker tracker) =>
    await tracker.ImportAsync(mode, request.Since, request.ClearTasks) is { } problem ? Results.BadRequest(problem) : Results.NoContent());

if (OperatingSystem.IsWindows())
    app.Lifetime.ApplicationStarted.Register(() =>
        Process.Start(new ProcessStartInfo("http://localhost:5178") { UseShellExecute = true })?.Dispose());

app.Run();

static async Task<IResult> ChangeStoryAsync(GameMode mode, GameService game, Func<GameService.Snapshot, bool> change)
{
    var known = false;
    await game.UpdateAsync(mode, s => known = change(s));
    return known ? Results.NoContent() : Results.NotFound();
}

static async Task<IResult> ListAsync(GameMode mode, string? seen, GameService game, LiveFeed feed, StashScan stash, Func<GameService.Snapshot, Advisor, object> list)
{
    // Asking for data also starts a price update when prices are getting old.
    await game.ReadAsync(mode, _ => 0);
    var (live, scan) = (feed.Current, stash.Current);
    var version = $"{mode}-{game.Revision}-{live.Revision}-{scan.Revision}";
    if (version == seen) return Results.NoContent();
    return await game.ReadAsync(mode, s =>
    {
        var advisor = s.Advisor();
        var last = live.Entries.Count > 0 && live.Entries[0] is var e && e.Mode == mode && s.Catalog.Items.TryGetValue(e.ItemId, out var item)
            ? new { Advice = Views.Advice(advisor.ForItem(item, e.FoundInRaid)), e.FoundInRaid, Unsure = e.Maybe is not null } : null;
        return Results.Ok(new { Version = version, UnsavedPages = scan.Mode == mode ? scan.Pages : 0, Last = last, List = list(s, advisor) });
    });
}

internal sealed record TaskChange(string Status);
internal sealed record StepChange(bool Done, bool Through);
internal sealed record ChapterChange(ChapterStatus Status);
internal sealed record PathChange(bool Chosen);
internal sealed record ObjectiveChange(int Done);
internal sealed record LiveChange(bool FoundInRaid);
internal sealed record StashItems(Dictionary<string, StashCount> Items);
internal sealed record SellChange(bool Sell);
internal sealed record StashAnswer(string Key, string? ItemId);
internal sealed record StashCountAnswer(int Id, int Count);
internal sealed record StashClear;
internal sealed record OverlayExample;
internal sealed record StashSave(int Revision, bool ReplaceAll);
internal sealed record PhoneChange(bool Enabled, bool NewKey);
internal sealed record LogFolderChange(string? Folder);
internal sealed record LogImportRequest(DateTime? Since, bool ClearTasks);
internal sealed record LevelChange(int Level);
internal sealed record Settings(int Level, string? Faction, bool FleaOpen, bool RefsBuilders, int MinValuePerSlot)
{
    public static Settings From(PlayerState p) => new(p.Level, p.Faction, p.FleaOpen, p.RefsBuilders, p.MinValuePerSlot);
    public void ApplyTo(PlayerState p) =>
        (p.Level, p.Faction, p.FleaOpen, p.RefsBuilders, p.MinValuePerSlot) = (Level, Faction, FleaOpen, RefsBuilders, MinValuePerSlot);
}

internal static class Views
{
    public static object Brief(Item i) => new { i.Id, i.Name, i.ShortName, i.IconLink, i.Slots };

    public static object Advice(ItemAdvice a) => new
    {
        Item = Brief(a.Item), a.Verdict, a.Summary, a.Sell, a.Owned,
        Needs = a.Needs.Select(n => new { n.Kind, n.Source, n.Detail, n.Count, n.Missing, n.FoundInRaid, n.Gate, Alternatives = n.ItemIds.Count }),
    };

    public static object NeedRow(Need n, Catalog catalog) => new
    {
        n.Kind, n.Source, n.Detail, n.Count, n.Missing, n.FoundInRaid, n.Gate,
        Alternatives = n.ItemIds.Count,
        Items = n.ItemIds.Where(catalog.Items.ContainsKey).Take(3).Select(id => Brief(catalog.Items[id])),
    };
}
