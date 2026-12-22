using System.Net;
using System.Text.Json;

internal sealed class ReleaseCatalog
{
    private static readonly HttpClient Github = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 1024 * 1024
    };
    private readonly SemaphoreSlim guard = new(1);
    private Catalog? cache;

    internal async Task<IResult> List(HttpContext http, Store store)
    {
        await using (var db = await store.Open(http.RequestAborted))
            await Store.Audit(db, Accounts.Actor(http), "check_server_release", "github");
        await guard.WaitAsync(http.RequestAborted);
        try
        {
            if (cache is { } saved && saved.CheckedAt > DateTimeOffset.UtcNow.AddMinutes(-2))
                return Results.Ok(saved);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://api.github.com/repos/calleograph/DLPsimple/releases?per_page=10");
            request.Headers.UserAgent.ParseAdd("DLPsimple/" + Administration.Version);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Github.SendAsync(request, http.RequestAborted);
            if (!response.IsSuccessStatusCode)
                throw new RequestError("Каталог GitHub недоступен. Проверьте соединение и права на релиз.", 503);
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(http.RequestAborted));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new RequestError("GitHub вернул некорректный каталог версий.", 503);
            var installed = Version.Parse(Administration.Version);
            var releases = new List<Release>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("tag_name", out var tagField) || tagField.GetString() is not { Length: > 1 } tag ||
                    tag[0] != 'v' || !Version.TryParse(tag[1..], out var version) || version.Build < 0 || version.Revision >= 0 ||
                    version.ToString(3) != tag[1..] || !item.TryGetProperty("assets", out var assets) ||
                    assets.ValueKind != JsonValueKind.Array)
                    continue;
                var names = assets.EnumerateArray().Select(asset => asset.TryGetProperty("name", out var name)
                    ? name.GetString() : "").ToHashSet();
                if (!names.Contains("server-release.json") || !names.Contains("server-release.json.sig"))
                    continue;
                var notes = item.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
                    ? body.GetString() ?? "" : "";
                releases.Add(new Release(tag, version.ToString(3), version > installed,
                    item.TryGetProperty("prerelease", out var prerelease) && prerelease.ValueKind == JsonValueKind.True,
                    item.TryGetProperty("published_at", out var published) && published.TryGetDateTimeOffset(out var stamp)
                        ? stamp : null, notes[..Math.Min(notes.Length, 8000)], $"https://github.com/calleograph/DLPsimple/releases/tag/{tag}",
                    names.Contains("DLPsimple-Setup-win-x64.exe") && names.Contains("SHA256SUMS") && names.Contains("SHA256SUMS.sig"),
                    names.Contains("DLPsimple-Agent-linux-x64.tar.gz") &&
                    names.Contains("DLPsimple-Agent-linux-x64.tar.gz.sig") &&
                    names.Contains("SHA256SUMS") && names.Contains("SHA256SUMS.sig")));
            }
            cache = new Catalog(Administration.Version, DateTimeOffset.UtcNow,
                releases.OrderByDescending(r => Version.Parse(r.Version)).Take(1).ToArray());
            return Results.Ok(cache);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            ex is OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            throw new RequestError("Проверка GitHub не выполнена. Проверьте DNS, HTTPS и доступ в интернет.", 503);
        }
        finally
        {
            guard.Release();
        }
    }

    private sealed record Catalog(string Installed, DateTimeOffset CheckedAt, Release[] Releases);
    private sealed record Release(string Tag, string Version, bool Upgrade, bool Prerelease, DateTimeOffset? PublishedAt,
        string Notes, string Url, bool HasWindowsPackage, bool HasLinuxPackage);
}
