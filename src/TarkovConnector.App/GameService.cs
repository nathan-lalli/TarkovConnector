using TarkovConnector.Core;

namespace TarkovConnector.App;

/// <summary>Holds each mode's catalog and player state, refreshing game data as it ages.</summary>
public sealed class GameService(TarkovDevClient client, PlayerStateStore store, ILogger<GameService> log)
{
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(5);

    private sealed class ModeData
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public Catalog? Catalog;
        public PlayerState? Player;
        public DateTimeOffset CheckedAt;
        public bool Offline;
        public Task? Refresh;
    }

    private int _revision;
    /// <summary>Goes up whenever prices or a player's progress change, so advice may be different.</summary>
    public int Revision => Volatile.Read(ref _revision);

    private readonly Dictionary<GameMode, ModeData> _modes = Enum.GetValues<GameMode>().ToDictionary(m => m, _ => new ModeData());

    public sealed record Snapshot(Catalog Catalog, PlayerState Player, DateTimeOffset CheckedAt, bool Offline)
    {
        public Advisor Advisor() => new(Catalog, Player, DateTimeOffset.UtcNow);
    }

    public async Task<T> ReadAsync<T>(GameMode mode, Func<Snapshot, T> read)
    {
        var data = _modes[mode];
        await data.Lock.WaitAsync();
        try { return read(await EnsureAsync(mode, data)); }
        finally { data.Lock.Release(); }
    }

    /// <summary>How far this mode's logs are applied. Doesn't need game data, so it never waits for a download.</summary>
    public async Task<(string? ProfileId, DateTime? Through)> LogPositionAsync(GameMode mode)
    {
        var data = _modes[mode];
        await data.Lock.WaitAsync();
        try
        {
            data.Player ??= store.Load(mode);
            return (data.Player.LogProfileId, data.Player.LogsAppliedThrough);
        }
        finally { data.Lock.Release(); }
    }

    public async Task UpdateAsync(GameMode mode, Action<Snapshot> change)
    {
        var data = _modes[mode];
        await data.Lock.WaitAsync();
        try
        {
            change(await EnsureAsync(mode, data));
            await store.SaveAsync(mode, data.Player!);
            Interlocked.Increment(ref _revision);
        }
        catch
        {
            data.Player = null; // Reload from disk so memory never disagrees with what was saved.
            throw;
        }
        finally { data.Lock.Release(); }
    }

    private async Task<Snapshot> EnsureAsync(GameMode mode, ModeData data)
    {
        data.Player ??= store.Load(mode);
        if (data.Catalog is null) await FetchAsync(mode, data);
        else if (DateTimeOffset.UtcNow - data.CheckedAt > RefreshAfter && data.Refresh is not { IsCompleted: false })
            data.Refresh = Task.Run(async () =>
            {
                // Answer from the current data while newer data downloads.
                try { await FetchAsync(mode, data); }
                catch (Exception e) { log.LogWarning(e, "Could not refresh {Mode} data", mode); }
            });
        return new Snapshot(data.Catalog!, data.Player, data.CheckedAt, data.Offline);
    }

    private async Task FetchAsync(GameMode mode, ModeData data)
    {
        var result = await client.FetchAsync(mode);
        if (result.Changed || data.Catalog is null) 
        {
            data.Catalog = CatalogParser.Parse(result.Data);
            Interlocked.Increment(ref _revision);
        }
        data.Offline = result.Offline;
        data.CheckedAt = DateTimeOffset.UtcNow;
    }
}
