using System.Net.Http.Json;
using System.Text.Json;

namespace AnimeSyncarr;

public record AnimeRef(int Ani, int Mal, int Count = 0, string? English = null, string? Romaji = null, string? Format = null);
public record Candidate(int First, AnimeRef Anime, bool Provisional = false);
public record SeasonInfo(Guid Season, string Name, int Number, int Tvdb, int Ani, int Mal, int Min, int Max, string Label = "");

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
            bool valid = true, provisional = false;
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
                if (s <= 0 || e is <= 0 or > 100000 || Number(target, "tvdb_id", tvdb) != tvdb)
                { valid = false; break; }
                // A guessed tail can identify a candidate, never its episode total.
                if (target.TryGetProperty("default", out var assumed) && assumed.ValueKind == JsonValueKind.True)
                {
                    if (cursor == start) { valid = false; break; }
                    provisional = true;
                }
                if (cursor == start) { season = s; first = e + start - from; }
                if (s != season || e + cursor - from != first + cursor - start) { valid = false; break; }
                cursor = Math.Min(end, to) + 1;
            }
            if (!valid || cursor != end + 1 || first is <= 0 or > 100000) continue;
            int mal = 0;
            if (entry.TryGetProperty("ids", out var ids) && ids.TryGetProperty("mal", out var mals) && mals.GetArrayLength() == 1)
                mal = mals[0].GetInt32();
            if (!index._rows.TryGetValue((tvdb, season), out var list)) index._rows[(tvdb, season)] = list = [];
            list.Add(new Candidate(first, new AnimeRef(ani, mal, end - start + 1), provisional));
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
                string query = "query($ids:[Int]){Page(perPage:50){media(type:ANIME," + filter + ":$ids){id idMal episodes format title{english romaji}}}}";
                using var reply = await _http.PostAsJsonAsync("https://graphql.anilist.co", new { query, variables = new { ids = batch } }, ct);
                if ((int)reply.StatusCode == 429) throw new ServiceError("AniList rate limited the scan. Wait a few minutes and try again.");
                reply.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(ct));
                if (doc.RootElement.TryGetProperty("errors", out _)) throw new InvalidDataException();
                foreach (var row in doc.RootElement.GetProperty("data").GetProperty("Page").GetProperty("media").EnumerateArray())
                {
                    var mal = row.GetProperty("idMal");
                    var count = row.GetProperty("episodes");
                    var title = row.GetProperty("title");
                    var item = new AnimeRef(row.GetProperty("id").GetInt32(), mal.ValueKind == JsonValueKind.Number ? mal.GetInt32() : 0,
                        count.ValueKind == JsonValueKind.Number ? count.GetInt32() : 0,
                        title.GetProperty("english").GetString(), title.GetProperty("romaji").GetString(), row.GetProperty("format").GetString());
                    if (item.Ani > 0 && item.Mal >= 0 && item.Count is >= 0 and <= 5000 && batch.Contains(byMal ? item.Mal : item.Ani))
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
        if (tv.Count > 0) return tv;
        return season.Ani > 0 || season.Mal > 0 ? [new(1, new(season.Ani, season.Mal))] : [];
    }

    private static string Key(string name) => new string(name.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    // Only compare the local season label with titles of an already identified
    // TVDB entry. A generic season number or partial series name is insufficient.
    private static bool SameSeason(SeasonInfo s, AnimeRef row)
    {
        if (row.Format is not ("TV" or "TV_SHORT" or "ONA")) return false;
        string label = Key(s.Label);
        if (label.Length < 5 || label == "SEASON" + s.Number) return false;
        foreach (var name in new[] { row.English, row.Romaji })
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            string key = Key(name);
            if (key == label) return true;
            // Some providers put a Roman numeral before the subtitle instead
            // of appending "Season N" to the English title.
            string suffix = "SEASON" + s.Number;
            string[] roman = ["", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X"];
            int colon = s.Label.IndexOf(':');
            if (s.Number is >= 2 and <= 10 && colon > 0 && key.EndsWith(suffix, StringComparison.Ordinal) &&
                s.Label[..colon].EndsWith(" " + roman[s.Number], StringComparison.OrdinalIgnoreCase) &&
                Key(s.Label.Remove(colon - roman[s.Number].Length, roman[s.Number].Length)) == key[..^suffix.Length])
                return true;
        }
        return false;
    }

    public static List<AnimeRef> Lookup(AnimeRef expected, List<AnimeRef> catalog) =>
        catalog.Where(x => expected.Ani > 0 ? x.Ani == expected.Ani : x.Mal == expected.Mal).ToList();

    public static List<Title> Confirm(SeasonInfo s, List<Candidate> suggestions, List<AnimeRef> catalog, bool needMal) =>
        Confirm(s, suggestions, catalog, needMal, out _);

    public static List<Title> Confirm(SeasonInfo s, List<Candidate> suggestions, List<AnimeRef> catalog, bool needMal, out string reason)
    {
        List<Title> matches = [];
        reason = "No season ID or usable TVDB episode range";
        if (suggestions.Count == 0) return [];
        if (s.Min != 1) { reason = $"Local numbering starts at E{s.Min}. Verify the offset"; return []; }
        int last = 0;
        foreach (var candidate in suggestions)
        {
            var expected = candidate.Anime;
            var found = Lookup(expected, catalog);
            if (found.Count != 1) { reason = "No unique AniList entry for this ID"; return []; }
            var row = found[0];
            if (row.Format == "MOVIE") { reason = "Provider ID points to a film"; return []; }
            if (needMal && row.Mal <= 0) { reason = "Missing MyAnimeList ID"; return []; }
            if (expected.Mal > 0 && row.Mal != expected.Mal) { reason = "AniList and MAL IDs disagree"; return []; }
            if (row.Count is < 1 or > 5000) { reason = "AniList has no usable episode total"; return []; }
            if (candidate.First != last + 1) { reason = "TVDB ranges overlap or have a gap"; return []; }

            bool conflict = last == 0 && ((s.Ani > 0 && s.Ani != row.Ani) || (s.Mal > 0 && s.Mal != row.Mal));
            if (conflict && !(expected.Count > 0 && SameSeason(s, row)))
            { reason = "Jellyfin IDs disagree with the TVDB season"; return []; }
            if (candidate.Provisional)
            {
                // Accept a partially indexed single season only with independent
                // corroboration. Never infer where the next part starts.
                if (suggestions.Count != 1 || row.Count < expected.Count ||
                    (!SameSeason(s, row) && (conflict || s.Ani == 0 && s.Mal == 0)))
                { reason = "TVDB has estimated episode placements"; return []; }
            }
            else if (expected.Count > 0 && row.Count != expected.Count)
            { reason = $"TVDB lists {expected.Count} episodes for this part and AniList lists {row.Count}"; return []; }
            last += row.Count;
            var title = new Title(Guid.NewGuid(), s.Season, s.Name, candidate.First, row.Count, row.Mal, row.Ani);
            if (matches.Any(title.Overlaps)) { reason = "Repeated service ID or overlapping ranges"; return []; }
            matches.Add(title);
        }
        if (s.Max > last) { reason = $"Local episodes reach E{s.Max}, catalog ends at E{last}"; return []; }
        reason = "";
        return matches;
    }
}
