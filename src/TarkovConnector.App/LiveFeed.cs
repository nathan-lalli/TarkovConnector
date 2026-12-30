using TarkovConnector.Core;

namespace TarkovConnector.App;

/// <summary>The items checked most recently on any device, newest first. The live view on every screen follows it.</summary>
public sealed class LiveFeed
{
    private const int Limit = 8;
    public sealed record Entry(GameMode Mode, string ItemId, bool FoundInRaid);
    private readonly Lock _lock = new();
    private List<Entry> _entries = [];
    private int _revision;

    public (int Revision, IReadOnlyList<Entry> Entries) Current { get { lock (_lock) return (_revision, _entries); } }

    public void Show(Entry entry)
    {
        lock (_lock)
        {
            _entries = [entry, .. _entries.Where(e => (e.Mode, e.ItemId) != (entry.Mode, entry.ItemId)).Take(Limit - 1)];
            _revision++;
        }
    }
}
