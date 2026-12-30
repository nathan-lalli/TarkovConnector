using System.Text.Json;
using System.Threading.Channels;
using TarkovConnector.Core;

namespace TarkovConnector.App;

/// <param name="Seconds">How long an answer stays.</param>
public sealed record OverlaySettings(bool Enabled, Corner Corner, int Seconds);
public sealed record OverlayStatus(bool Enabled, Corner Corner, int Seconds, string? Problem);

/// <summary>Shows the answer to each scan on top of the game, unless the player turns it off. Lookups on other devices don't show.</summary>
public sealed class Overlay : BackgroundService
{
    private readonly string _file;
    private readonly GameService _game;
    private readonly ILogger<Overlay> _log;
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly Lock _lock = new();
    // Only the newest answer matters.
    private readonly Channel<LiveFeed.State> _answers = Channel.CreateBounded<LiveFeed.State>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private OverlaySettings _settings = new(true, Corner.TopLeft, 6);
    private OverlayWindow? _window;
    private string? _problem;

    public Overlay(LiveFeed feed, GameService game, string dataDirectory, ILogger<Overlay> log)
    {
        (_game, _log) = (game, log);
        _file = Path.Combine(dataDirectory, "overlay.json");
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<OverlaySettings>(File.ReadAllBytes(_file)) is { } saved && Valid(saved)) _settings = saved;
        }
        catch (JsonException e) { log.LogWarning(e, "Ignoring unreadable {File}", _file); }
        feed.Scanned += state => { if (Status.Enabled) _answers.Writer.TryWrite(state); };
    }

    public OverlayStatus Status { get { lock (_lock) return new(_settings.Enabled, _settings.Corner, _settings.Seconds, _problem); } }

    private static bool Valid(OverlaySettings s) => Enum.IsDefined(s.Corner) && s.Seconds is >= 2 and <= 30;

    /// <returns>Why the settings were refused, or null if they were saved.</returns>
    public async Task<string?> SetAsync(OverlaySettings settings)
    {
        if (!Valid(settings)) return "Pick a corner, and a time from 2 to 30 seconds.";
        await _saving.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            await AtomicFile.WriteAsync(_file, JsonSerializer.SerializeToUtf8Bytes(settings));
            lock (_lock)
            {
                (_settings, _problem) = (settings, null);
                if (!settings.Enabled) CloseWindow();
            }
            return null;
        }
        finally { _saving.Release(); }
    }

    /// <summary>Clears the screen for a screenshot.</summary>
    public void Hide()
    {
        if (OperatingSystem.IsWindows()) lock (_lock) _window?.Hide();
    }

    public void ShowExample() => Show(new OverlayCard("KEEP", new(0x5F, 0xBF, 0x6B), "Example item", "This is where answers show up while you play.", "₽35,200 · Skier"));

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            await foreach (var state in _answers.Reader.ReadAllAsync(stopping))
            {
                try { if (await CardForAsync(state) is { } card) Show(card); }
                catch (Exception e) { Fail(e); }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally { lock (_lock) CloseWindow(); }
    }

    public async Task<OverlayCard?> CardForAsync(LiveFeed.State state)
    {
        if (state.Message is { } message) return OverlayCard.Notice(state.Title ?? "", message);
        if (state.Entries.Count == 0) return null;
        var entry = state.Entries[0];
        return await _game.ReadAsync(entry.Mode, s => s.Catalog.Items.TryGetValue(entry.ItemId, out var item)
            ? OverlayCard.For(s.Advisor().ForItem(item, entry.FoundInRaid), entry.FoundInRaid, entry.Maybe is not null) : null);
    }

    private void Show(OverlayCard card)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var (x, y) = ScreenCapture.Pointer();
            var monitor = ScreenCapture.MonitorAt(x, y);
            var picture = card.Draw(monitor.Height / 1080f);
            lock (_lock)
            {
                if (!_settings.Enabled) { picture.Dispose(); return; }
                var (left, top) = OverlayCard.Place(_settings.Corner, picture.Width, picture.Height, monitor, x, y);
                _window ??= new OverlayWindow(Fail);
                _window.Show(picture, left, top, TimeSpan.FromSeconds(_settings.Seconds));
            }
        }
        catch (Exception e) { Fail(e); }
    }

    // Runs on the window's thread too. The lock is never held while waiting for that thread without a time limit.
    private void Fail(Exception e)
    {
        _log.LogWarning(e, "The overlay failed");
        lock (_lock) _problem = $"The overlay couldn't be shown: {e.Message}";
    }

    private void CloseWindow()
    {
        if (OperatingSystem.IsWindows()) _window?.Dispose();
        _window = null;
    }
}
