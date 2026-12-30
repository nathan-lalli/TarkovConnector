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

var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(60) };
http.DefaultRequestHeaders.UserAgent.ParseAdd("eft-companion/1.0");
builder.Services.AddSingleton(new TarkovDevClient(http, Path.Combine(dataDirectory, "cache")));
builder.Services.AddSingleton(new PlayerStateStore(dataDirectory));
builder.Services.AddSingleton<GameService>();
builder.Services.AddSingleton(s => new LogTracker(s.GetRequiredService<GameService>(), dataDirectory, s.GetRequiredService<ILogger<LogTracker>>()));
builder.Services.AddHostedService(s => s.GetRequiredService<LogTracker>());
builder.Services.AddSingleton(new ItemImages(http, Path.Combine(dataDirectory, "images")));
builder.Services.AddSingleton(s => new ItemScanner(s.GetRequiredService<GameService>(), s.GetRequiredService<ItemImages>(),
    s.GetRequiredService<LiveFeed>(), dataDirectory, s.GetRequiredService<ILogger<ItemScanner>>()));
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
        if (!(known = s.Catalog.Tasks.Values.Any(t => t.Objectives.Any(o => o.Id == id)))) return;
        s.Player.ObjectiveProgress[id] = change.Done;
    });
    return known ? Results.NoContent() : Results.NotFound();
});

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
    return Results.Ok(new { Version = version, Items = items, Around = around, state.Message });
});

var scan = app.MapGroup("/api/scan");
scan.MapGet("", (ItemScanner scanner) => scanner.Status);
scan.MapPut("", async (ScanSettings settings, ItemScanner scanner) =>
    await scanner.SetAsync(settings) is { } problem ? Results.BadRequest(problem) : Results.NoContent());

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

internal sealed record TaskChange(string Status);
internal sealed record ObjectiveChange(int Done);
internal sealed record LiveChange(bool FoundInRaid);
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
