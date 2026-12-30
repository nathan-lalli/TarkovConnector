using System.Runtime.Versioning;
using System.Text.Json;
using TarkovConnector.Core;
using TarkovConnector.Vision;

namespace TarkovConnector.App;

public sealed record ScanSettings(bool Enabled, GameMode Mode, string Key);
/// <param name="Progress">What it is busy preparing, or null when idle or ready.</param>
public sealed record ScanStatus(
    bool Enabled, GameMode Mode, string Key, IReadOnlyList<string> Keys, int ItemCount, string? Progress, string? Problem);

/// <summary>
/// Names the item under the mouse pointer when a key is pressed, using only a picture of the screen. On the page arrows
/// of the game's item search it reads the whole page into the stash scan instead.
/// </summary>
public sealed class ItemScanner(GameService game, ItemImages images, LiveFeed feed, StashScan stash, Overlay overlay, string dataDirectory, ILogger<ItemScanner> log) : BackgroundService
{
    private readonly string _file = Path.Combine(dataDirectory, "scan.json");
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly Lock _lock = new();
    private ScanSettings _settings = new(false, GameMode.Seasonal, "F8");
    private CancellationTokenSource _changed = new();
    private int _itemCount;
    private string? _progress, _problem;

    public ScanStatus Status
    {
        get { lock (_lock) return new(_settings.Enabled, _settings.Mode, _settings.Key, Hotkey.Keys, _itemCount, _progress, _problem); }
    }

    /// <returns>Why the settings were refused, or null if they were saved.</returns>
    public async Task<string?> SetAsync(ScanSettings settings)
    {
        if (!Hotkey.Keys.Contains(settings.Key) || !Enum.IsDefined(settings.Mode)) return "Pick one of the listed keys.";
        await _saving.WaitAsync();
        try
        {
            Directory.CreateDirectory(dataDirectory);
            await AtomicFile.WriteAsync(_file, JsonSerializer.SerializeToUtf8Bytes(settings));
            CancellationTokenSource previous;
            lock (_lock)
            {
                (previous, _changed) = (_changed, new CancellationTokenSource());
                _settings = settings;
                (_progress, _problem) = (settings.Enabled ? "Starting…" : null, null);
            }
            await previous.CancelAsync();
            return null;
        }
        finally { _saving.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        await Task.Yield();
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<ScanSettings>(await File.ReadAllBytesAsync(_file, stopping)) is { } saved
                && Hotkey.Keys.Contains(saved.Key))
                lock (_lock) _settings = saved;
        }
        catch (JsonException e) { log.LogWarning(e, "Ignoring unreadable {File}", _file); }

        while (!stopping.IsCancellationRequested)
        {
            ScanSettings settings;
            CancellationToken changed;
            lock (_lock) (settings, changed) = (_settings, _changed.Token);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(stopping, changed);
            try
            {
                if (settings.Enabled) await RunAsync(settings, either.Token);
                await Task.Delay(Timeout.Infinite, either.Token);
            }
            catch (OperationCanceledException) when (either.IsCancellationRequested) { }
            catch (Exception e)
            {
                log.LogWarning(e, "Item scanning stopped");
                Report(either.Token, null, $"Scanning stopped: {e.Message}");
                try { await Task.Delay(TimeSpan.FromMinutes(1), either.Token); } catch (OperationCanceledException) { }
            }
        }
    }

    private async Task RunAsync(ScanSettings settings, CancellationToken ct)
    {
        Report(ct, "Getting item data…", null);
        var recognizer = await PrepareAsync(settings.Mode, ct);
        if (!OperatingSystem.IsWindows())
        {
            Report(ct, null, "Scanning only works on Windows.");
            return;
        }
        await FollowKeyAsync(recognizer, settings, ct);
    }

    [SupportedOSPlatform("windows")]
    private async Task FollowKeyAsync(ItemRecognizer recognizer, ScanSettings settings, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(1, 1);
        var latest = new CancellationTokenSource();
        var pressed = Hotkey.ListenAsync(settings.Key, () =>
        {
            // A new press replaces whatever the previous one was still doing.
            latest.Cancel();
            var mine = (latest = CancellationTokenSource.CreateLinkedTokenSource(ct)).Token;
            try
            {
                var (px, py) = ScreenCapture.Pointer();
                overlay.Hide();
                var (screen, x, y) = ScreenCapture.At(px, py);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await gate.WaitAsync(mine);
                        try { await ScanAsync(recognizer, settings.Mode, screen, x, y, new SecondLook((px, py), 40 * screen.Height / 1080).NextAsync, mine); }
                        finally { gate.Release(); }
                    }
                    catch (Exception) when (mine.IsCancellationRequested) { }
                    catch (Exception e) { log.LogError(e, "Scan failed"); feed.Say("The scan failed. Try again."); }
                }, CancellationToken.None);
            }
            catch (Exception e)
            {
                log.LogError(e, "Could not capture the screen");
                feed.Say("Couldn't take a picture of the screen.");
            }
        }, ct);
        if (!pressed.IsCompleted) Report(ct, null, null);
        await pressed;
        await latest.CancelAsync();
        await gate.WaitAsync(CancellationToken.None); // Let a running scan finish before its gate goes away.
    }

    /// <summary>Pictures the same spot again each time the pointer moves away, which takes the game's tooltip with it.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class SecondLook((int X, int Y) start, int step)
    {
        private readonly long _until = Environment.TickCount64 + 3000;
        private readonly (int X, int Y) _origin = start;
        private (int X, int Y) _last = start;

        /// <returns>A new picture, or null once it is no longer worth waiting.</returns>
        public async Task<Raster?> NextAsync(CancellationToken ct)
        {
            while (Environment.TickCount64 < _until)
            {
                await Task.Delay(30, ct);
                var (px, py) = ScreenCapture.Pointer();
                if (Math.Max(Math.Abs(px - _last.X), Math.Abs(py - _last.Y)) < step) continue;
                _last = (px, py);
                await Task.Delay(60, ct); // Give the game a few frames to hide the tooltip.
                return ScreenCapture.At(_origin.X, _origin.Y).Screen;
            }
            return null;
        }
    }

    /// <summary>Downloads missing pictures and loads them for comparison.</summary>
    public async Task<ItemRecognizer> PrepareAsync(GameMode mode, CancellationToken ct)
    {
        var items = await game.ReadAsync(mode, s => s.Catalog.Items.Values.Where(i => !i.IsPreset).ToList());
        var missing = await images.DownloadMissingAsync(items, (done, total) =>
        {
            if (done % 25 == 0) Report(ct, $"Downloading item pictures: {done:N0} of {total:N0}", null);
        }, ct);
        if (missing > 0) log.LogInformation("{Count} items have no picture and can't be recognised", missing);
        Report(ct, "Loading item pictures…", null);
        var recognizer = new ItemRecognizer(items, images.Load);
        if (recognizer.ItemCount == 0) throw new InvalidOperationException("no item pictures could be downloaded. Check your internet connection.");
        lock (_lock) if (!ct.IsCancellationRequested) _itemCount = recognizer.ItemCount;
        return recognizer;
    }

    /// <summary>Reads a page of the item search, or shows the pointed-at item first and then what lies around it.</summary>
    /// <param name="lookAgain">Gives another picture of the same spot, or null to settle for what was seen so far.</param>
    public async Task ScanAsync(
        ItemRecognizer recognizer, GameMode mode, Raster screen, double x, double y, Func<CancellationToken, Task<Raster?>> lookAgain, CancellationToken ct)
    {
        if (recognizer.ReadSearchPage(screen, x, y) is { } page)
        {
            var money = await game.ReadAsync(mode, s => s.Catalog.Items.Values.Where(i => i.IsMoney).Select(i => i.Id).ToHashSet());
            ct.ThrowIfCancellationRequested();
            var added = stash.Add(mode, page, money.Contains);
            feed.Say($"{added.Items} items{(added.Unsure > 0 ? $", {added.Unsure} to check" : "")}. "
                + "Go to the next page and press the key again, or open the Stash tab to finish.",
                added.Again ? $"Page {added.Page} read again" : $"Page {added.Page} added");
            return;
        }
        var at = recognizer.Locate(screen, x, y);
        ct.ThrowIfCancellationRequested();
        if (at.Item is not { Clear: true })
        {
            const string hint = "Move the mouse off the item so its tooltip goes away. The app will look again.";
            // A clear match later replaces this. Anything less only does if it is better.
            if (at.Item is { Confident: true } likely) Show(likely); else feed.Say(hint);
            while (at.Item is not { Clear: true } && await lookAgain(ct) is { } again)
            {
                var next = recognizer.Locate(again, x, y);
                ct.ThrowIfCancellationRequested();
                if (next.Item is { } better && better.Score > (at.Item?.Score ?? 0)) at = next;
            }
            if (at.Item is null)
            {
                feed.Say("Point at the middle of an item in your stash or a container, then press the key again.");
                return;
            }
        }
        Show(at.Item!);
        var item = at.Item!;
        var around = recognizer.Surroundings(at).Where(i => (i.Left, i.Top) != (item.Left, item.Top)).Select(i => (i.ItemId, i.FoundInRaid)).ToList();
        ct.ThrowIfCancellationRequested();
        if (around.Count > 0) feed.ShowAround(new LiveFeed.Nearby(mode, around));

        void Show(FoundItem i) => feed.Show(new LiveFeed.Entry(mode, i.ItemId, i.FoundInRaid, i.Confident ? null : i.Alternatives), scanned: true);
    }

    private void Report(CancellationToken current, string? progress, string? problem)
    {
        lock (_lock) if (!current.IsCancellationRequested) (_progress, _problem) = (progress, problem);
    }
}
