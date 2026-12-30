using TarkovConnector.Core;

namespace TarkovConnector.App;

/// <summary>The items checked most recently on any device, newest first. The live view on every screen follows it.</summary>
public sealed class LiveFeed
{
    private const int Limit = 8;
    /// <param name="Maybe">Other items it could be, when a scan wasn't sure.</param>
    public sealed record Entry(GameMode Mode, string ItemId, bool FoundInRaid, IReadOnlyList<string>? Maybe = null);
    /// <summary>Items lying next to the one that was scanned.</summary>
    public sealed record Nearby(GameMode Mode, IReadOnlyList<(string ItemId, bool FoundInRaid)> Items);
    public sealed record State(int Revision, IReadOnlyList<Entry> Entries, Nearby? Around, string? Title, string? Message);

    private readonly Lock _lock = new();
    private State _state = new(0, [], null, null, null);

    public State Current { get { lock (_lock) return _state; } }

    public void Show(Entry entry)
    {
        lock (_lock)
        {
            var rest = _state.Entries.Where(e => (e.Mode, e.ItemId) != (entry.Mode, entry.ItemId)).Take(Limit - 1);
            _state = new State(_state.Revision + 1, [entry, .. rest], null, null, null);
        }
    }

    public void ShowAround(Nearby around)
    {
        lock (_lock) _state = _state with { Revision = _state.Revision + 1, Around = around };
    }

    /// <summary>Tells the player something, until the next item is shown.</summary>
    public void Say(string message, string title = "Can't make out that item")
    {
        lock (_lock) _state = _state with { Revision = _state.Revision + 1, Around = null, Title = title, Message = message };
    }
}
