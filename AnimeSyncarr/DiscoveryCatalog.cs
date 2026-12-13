using System.Net.Http.Json;
using System.Text.Json;

namespace AnimeSyncarr;

public record AnimeRef(int Ani, int Mal, int Count = 0);
public record Candidate(int First, AnimeRef Anime);
public record SeasonInfo(Guid Season, string Name, int Number, int Tvdb, int Ani, int Mal, int Min, int Max);

public sealed class TvIndex
{
    private readonly Dictionary<(int, int), List<Candidate>> _rows = [];

    public IReadOnlyList<Candidate> Find(int tvdb, int season) =>
        _rows.TryGetValue((tvdb, season), out var rows) ? rows : [];

    private static int Number(JsonElement value, string name, int fallback = 0) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var n) &&
        n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var id) ? id : fallback;

    // animap v2 joins AniList entries to AniDB episode runs. Only accept a
    // single, sequential, one-to-one placement in a regular TVDB season.
    public static TvIndex Parse(byte[] bytes)
    {
        using var data = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 20 });
        var root = data.RootElement;
        if (Number(root, "version") != 2) throw new InvalidDataException();
        var index = new TvIndex();
        var anime = root.GetProperty("anime").EnumerateArray().ToDictionary(a => Number(a, "anidb_id"));
        foreach (var entry in root.GetProperty("entries").EnumerateArray())
        {
            int ani = Number(entry, "anilist_id");
            if (ani <= 0 || !entry.TryGetProperty("parts", out var parts) || parts.GetArrayLength() != 1) continue;
            var part = parts[0];
            if (part.GetProperty("kind").GetString() != "regular" ||
                !anime.TryGetValue(Number(part, "anidb_id"), out var series)) continue;
            int tvdb = Number(series, "tvdb_id");
            if (tvdb <= 0 || !series.TryGetProperty("last", out var last) || !series.TryGetProperty("episodes", out var runs)) continue;
            int start = Number(part, "start", 1), end = Number(part, "end", Number(last, "regular"));
            if (start <= 0 || end < start || end > 5000) continue;
            int cursor = start, season = 0, first = 0;
            bool valid = true;
            foreach (var run in runs.EnumerateArray())
            {
                if (run.GetProperty("kind").GetString() != "regular") continue;
                int from = Number(run, "start"), to = Number(run, "end");
                if (to < start || from > end) continue;
                if (from <= 0 || to < from || Math.Max(from, start) != cursor ||
                    !run.TryGetProperty("tvdb", out var targets) || targets.GetArrayLength() != 1)
                { valid = false; break; }
                var target = targets[0];
                int s = Number(target, "season"), e = Number(target, "episode");
                if (s <= 0 || e is <= 0 or > 100000 || Number(target, "tvdb_id", tvdb) != tvdb ||
                    target.TryGetProperty("default", out var assumed) && assumed.ValueKind == JsonValueKind.True)
                { valid = false; break; }
                if (cursor == start) { season = s; first = e + start - from; }
                if (s != season || e + cursor - from != first + cursor - start) { valid = false; break; }
                cursor = Math.Min(end, to) + 1;
            }
            if (!valid || cursor != end + 1 || first is <= 0 or > 100000) continue;
            int mal = 0;
            if (entry.TryGetProperty("ids", out var ids) && ids.TryGetProperty("mal", out var mals) && mals.GetArrayLength() == 1)
                mal = mals[0].GetInt32();
            if (!index._rows.TryGetValue((tvdb, season), out var list)) index._rows[(tvdb, season)] = list = [];
            list.Add(new Candidate(first, new AnimeRef(ani, mal, end - start + 1)));
        }
        return index;
    }
}

public sealed class DiscoveryCatalog : IDisposable
{
    private readonly HttpClient _http;
    private TvIndex? _index;
    private DateTimeOffset _expires;

    public DiscoveryCatalog() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { }

    public DiscoveryCatalog(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(50), MaxResponseContentBufferSize = 24000000 };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AnimeSyncarr/0.2");
    }

    public void Dispose() => _http.Dispose();

    public async Task<TvIndex> Index(CancellationToken ct)
    {
        if (_index != null && DateTimeOffset.UtcNow < _expires) return _index;
        var uri = new Uri("https://github.com/cplieger/animap/releases/latest/download/animap.json");
        for (int i = 0; i < 4; i++)
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException();
            using var r = await _http.GetAsync(uri, ct);
            if ((int)r.StatusCode is 301 or 302 or 307 or 308 && r.Headers.Location != null)
            {
                uri = new Uri(uri, r.Headers.Location);
                continue;
            }
            r.EnsureSuccessStatusCode();
            _index = TvIndex.Parse(await r.Content.ReadAsByteArrayAsync(ct));
            _expires = DateTimeOffset.UtcNow.AddDays(1);
            return _index;
        }
        throw new InvalidDataException();
    }

    // Anonymous metadata lookup. Never pass playback details, titles, file paths
    // or OAuth credentials to either of the discovery endpoints.
    public async Task<List<AnimeRef>> Resolve(IEnumerable<AnimeRef> requested, CancellationToken ct)
    {
        List<AnimeRef> catalog = [];
        bool first = true;
        foreach (bool byMal in new[] { false, true })
        {
            var ids = requested.Where(x => (x.Ani == 0) == byMal).Select(x => byMal ? x.Mal : x.Ani);
            foreach (var batch in ids.Where(x => x > 0).Distinct().Chunk(40))
            {
                if (!first) await Task.Delay(2500, ct);
                first = false;
                string filter = byMal ? "idMal_in" : "id_in";
                string query = "query($ids:[Int]){Page(perPage:50){media(type:ANIME," + filter + ":$ids){id idMal episodes}}}";
                using var reply = await _http.PostAsJsonAsync("https://graphql.anilist.co", new { query, variables = new { ids = batch } }, ct);
                if ((int)reply.StatusCode == 429) throw new ServiceError("AniList rate limited the scan. Wait a few minutes and try again.");
                reply.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(ct));
                if (doc.RootElement.TryGetProperty("errors", out _)) throw new InvalidDataException();
                foreach (var row in doc.RootElement.GetProperty("data").GetProperty("Page").GetProperty("media").EnumerateArray())
                {
                    var mal = row.GetProperty("idMal");
                    var count = row.GetProperty("episodes");
                    if (count.ValueKind != JsonValueKind.Number) continue;
                    var item = new AnimeRef(row.GetProperty("id").GetInt32(), mal.ValueKind == JsonValueKind.Number ? mal.GetInt32() : 0, count.GetInt32());
                    if (item.Ani > 0 && item.Mal >= 0 && item.Count is > 0 and <= 5000 && batch.Contains(byMal ? item.Mal : item.Ani))
                        catalog.Add(item);
                }
            }
        }
        return catalog.Distinct().ToList();
    }
}

public static class Matcher
{
    public static List<Candidate> Suggest(SeasonInfo season, TvIndex index)
    {
        if (season.Number <= 0 || season.Min <= 0 || season.Max < season.Min) return [];
        var tv = index.Find(season.Tvdb, season.Number).OrderBy(x => x.First).ToList();
        var direct = new AnimeRef(season.Ani, season.Mal);
        if (tv.Count == 0)
            return direct is { Ani: > 0 } or { Mal: > 0 } ? [new(1, direct)] : [];
        // Season metadata and TVDB ordering must agree on the first part.
        if (direct.Ani > 0 && direct.Ani != tv[0].Anime.Ani ||
            direct.Mal > 0 && tv[0].Anime.Mal > 0 && direct.Mal != tv[0].Anime.Mal) return [];
        if (direct.Mal > 0) tv[0] = new(tv[0].First, tv[0].Anime with { Mal = direct.Mal });
        int next = 1;
        foreach (var part in tv)
        {
            if (part.First != next) return [];
            next += part.Anime.Count;
        }
        return tv;
    }

    public static List<Title> Confirm(SeasonInfo s, List<Candidate> suggestions, List<AnimeRef> catalog, bool needMal)
    {
        List<Title> matches = [];
        if (suggestions.Count == 0 || s.Min != 1) return matches;
        int last = 0;
        foreach (var candidate in suggestions)
        {
            var expected = candidate.Anime;
            var found = catalog.Where(x => expected.Ani > 0 ? x.Ani == expected.Ani : x.Mal == expected.Mal).ToList();
            if (found.Count != 1) return [];
            var row = found[0];
            if ((needMal && row.Mal <= 0) || (expected.Mal > 0 && row.Mal != expected.Mal) ||
                (expected.Count > 0 && row.Count != expected.Count) || row.Count is < 1 or > 5000 ||
                candidate.First != last + 1) return [];
            last += row.Count;
            var title = new Title(Guid.NewGuid(), s.Season, s.Name, candidate.First, row.Count, row.Mal, row.Ani);
            if (matches.Any(title.Overlaps)) return [];
            matches.Add(title);
        }
        return s.Max <= last ? matches : [];
    }
}
