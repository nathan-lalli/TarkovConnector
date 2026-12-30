using TarkovConnector.Core;

namespace TarkovConnector.App;

/// <summary>Keeps tarkov.dev's inventory pictures on disk. The first download is about 50 MB; later only new items are fetched.</summary>
public sealed class ItemImages(HttpClient http, string directory)
{
    private string FileFor(string itemId) => Path.Combine(directory, itemId + ".img");

    public byte[]? Load(string itemId) => File.Exists(FileFor(itemId)) ? File.ReadAllBytes(FileFor(itemId)) : null;

    /// <summary>Downloads whatever is missing. Items without a picture are skipped, and tried again next time.</summary>
    /// <returns>How many pictures are still missing.</returns>
    public async Task<int> DownloadMissingAsync(IEnumerable<Item> items, Action<int, int> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var wanted = items.Where(i => i.GridImageLink is not null && IsFileName(i.Id) && !File.Exists(FileFor(i.Id))).ToList();
        int done = 0, failed = 0;
        await Parallel.ForEachAsync(wanted, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (item, token) =>
        {
            try { await AtomicFile.WriteAsync(FileFor(item.Id), await http.GetByteArrayAsync(item.GridImageLink, token), token); }
            catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or TaskCanceledException) { Interlocked.Increment(ref failed); }
            progress(Interlocked.Increment(ref done), wanted.Count);
        });
        return failed;
    }

    private static bool IsFileName(string id) => id.Length > 0 && id.All(char.IsAsciiLetterOrDigit);
}
