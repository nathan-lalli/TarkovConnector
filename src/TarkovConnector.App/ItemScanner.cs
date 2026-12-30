using System.Runtime.Versioning;
using System.Text.Json;
using TarkovConnector.Core;
using TarkovConnector.Vision;

namespace TarkovConnector.App;

public sealed record ScanSettings(bool Enabled, GameMode Mode, string Key);
/// <param name="Progress">What it is busy preparing, or null when idle or ready.</param>
public sealed record ScanStatus(
    bool Enabled, GameMode Mode, string Key, IReadOnlyList<string> Keys, int ItemCount, string? Progress, string? Problem);

/// <summary>Names the item under the mouse pointer when a key is pressed, using only a picture of the screen.</summary>
public sealed class ItemScanner(GameService game, ItemImages images, LiveFeed feed, string dataDirectory, ILogger<ItemScanner> log) : BackgroundService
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
        // One scan at a time: presses during a scan are dropped rather than queued.
        var busy = 0;
        var pressed = Hotkey.ListenAsync(settings.Key, () =>
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                var (screen, x, y) = ScreenCapture.UnderCursor();
                _ = Task.Run(() =>
                {
                    try { Scan(recognizer, settings.Mode, screen, x, y); }
                    catch (Exception e) { log.LogError(e, "Scan failed"); feed.Say("The scan failed. Try again."); }
                    finally { Volatile.Write(ref busy, 0); }
                }, CancellationToken.None);
            }
            catch (Exception e)
            {
                Volatile.Write(ref busy, 0);
                log.LogError(e, "Could not capture the screen");
                feed.Say("Couldn't take a picture of the screen.");
            }
        }, ct);
        if (!pressed.IsCompleted) Report(ct, null, null);
        await pressed;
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

    /// <summary>Shows the pointed-at item first, then what lies around it.</summary>
    public void Scan(ItemRecognizer recognizer, GameMode mode, Raster screen, double x, double y)
    {
        var at = recognizer.Locate(screen, x, y);
        if (at.Item is not { } item)
        {
            feed.Say("Point at the middle of an item in your stash or a container, then press the key again.");
            return;
        }
        feed.Show(new LiveFeed.Entry(mode, item.ItemId, item.FoundInRaid, item.Confident ? null : item.Alternatives));
        var around = recognizer.Surroundings(at).Where(i => (i.Left, i.Top) != (item.Left, item.Top)).Select(i => (i.ItemId, i.FoundInRaid)).ToList();
        if (around.Count > 0) feed.ShowAround(new LiveFeed.Nearby(mode, around));
    }

    private void Report(CancellationToken current, string? progress, string? problem)
    {
        lock (_lock) if (!current.IsCancellationRequested) (_progress, _problem) = (progress, problem);
    }
}
