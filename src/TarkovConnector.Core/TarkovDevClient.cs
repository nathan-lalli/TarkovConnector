using System.Net;
using System.Net.Http.Headers;

namespace TarkovConnector.Core;

public sealed record RawGameData(
    byte[] Items, byte[] ItemStrings, byte[] Tasks, byte[] TaskStrings,
    byte[] Hideout, byte[] HideoutStrings, byte[] Traders, byte[] TraderStrings);

public sealed record FetchResult(RawGameData Data, bool Changed, bool Offline);

/// <summary>Downloads tarkov.dev JSON with ETag revalidation, falling back to the disk cache when offline.</summary>
public sealed class TarkovDevClient(HttpClient http, string cacheDirectory)
{
    private static readonly Uri Base = new("https://json.tarkov.dev/");

    public async Task<FetchResult> FetchAsync(GameMode mode, CancellationToken ct = default)
    {
        string[] names = ["items", "items_en", "tasks", "tasks_en", "hideout", "hideout_en", "traders", "traders_en"];
        var files = await Task.WhenAll(names.Select(n => GetAsync($"{mode.Slug()}/{n}", ct)));
        return new FetchResult(
            new RawGameData(files[0].Body, files[1].Body, files[2].Body, files[3].Body,
                files[4].Body, files[5].Body, files[6].Body, files[7].Body),
            files.Any(f => f.Changed), files.Any(f => f.Offline));
    }

    private async Task<(byte[] Body, bool Changed, bool Offline)> GetAsync(string path, CancellationToken ct)
    {
        var bodyFile = Path.Combine(cacheDirectory, path.Replace('/', '_') + ".json");
        var tagFile = bodyFile + ".etag";
        var cached = File.Exists(bodyFile);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Base, path));
            if (cached && File.Exists(tagFile) && EntityTagHeaderValue.TryParse(await File.ReadAllTextAsync(tagFile, ct), out var tag))
                request.Headers.IfNoneMatch.Add(tag);
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotModified && cached)
                return (await File.ReadAllBytesAsync(bodyFile, ct), false, false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsByteArrayAsync(ct);

            Directory.CreateDirectory(cacheDirectory);
            // Drop the tag first so an interrupted write can never pair a new tag with an old body.
            File.Delete(tagFile);
            await AtomicFile.WriteAsync(bodyFile, body, ct);
            if (response.Headers.ETag is { } etag) await File.WriteAllTextAsync(tagFile, etag.ToString(), ct);
            return (body, true, false);
        }
        catch (Exception e) when (cached && !ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or HttpIOException)
        {
            return (await File.ReadAllBytesAsync(bodyFile, ct), false, true);
        }
    }
}

public static class AtomicFile
{
    public static async Task WriteAsync(string path, byte[] body, CancellationToken ct = default)
    {
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, body, ct);
        File.Move(temp, path, overwrite: true);
    }
}
