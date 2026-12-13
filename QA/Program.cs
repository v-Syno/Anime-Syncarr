using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AnimeSyncarr;
using System.Reflection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;

var passed = 0;
void Test(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
    Console.WriteLine("PASS " + description);
    passed++;
}
async Task Reject(Func<Task> f, string description)
{
    try { await f(); }
    catch (ServiceError ex) { Test(!ex.Message.Contains("secret"), description); return; }
    throw new Exception(description);
}
var day = new DateOnly(2026, 12, 13);
Title NewTitle() => new(Guid.NewGuid(), Guid.NewGuid(), "Sample", 13, 3, 50, 60);
var t = NewTitle();
Test(!Title.Reached(84, 100, 85) && Title.Reached(85, 100, 85), "threshold boundary");
Test(!Title.Reached(100, 0, 85) && !Title.Reached(-1, 100, 85), "bad runtime and position");
Test(Title.Reached(long.MaxValue, long.MaxValue, 100), "large tick values");
Test(!t.Observe(11, 12, true, day), "ignore outside split");
Test(t.Observe(15, 15, true, day) && t.Progress == 0 && t.Finished == null, "finale alone");
Test(!t.Observe(15, 15, true, day), "deduplicate");
Test(t.Observe(13, 13, true, day) && t.Progress == 1 && t.Finished == null, "gap");
Test(!t.Rate(0, 0) && !t.Rate(4, 10) && !t.Rate(1, 11), "invalid ratings");
Test(!t.Rate(0, 9), "reject premature title score");
var shortPart = NewTitle() with { First = 1, Count = 2 };
var longPart = NewTitle() with { First = 3, Count = 14, Season = shortPart.Season };
shortPart.Observe(1, 2, true, day);
longPart.Observe(3, 14, true, day);
longPart.Observe(16, 16, true, day);
Test(!WebRatingsController.Complete([shortPart, longPart]), "season prompt waits for gap across split parts");
longPart.Observe(15, 15, true, day);
Test(WebRatingsController.Complete([shortPart, longPart]) && !WebRatingsController.Complete([]), "season prompt uses actual episode totals");
Test(t.Rate(1, 8) && t.Score == 0 && t.Ratings[1] == 8, "local episode rating");
Test(t.Observe(14, 14, true, day) && t.Finished == day && t.Progress == 3, "gap filled last");
Test(!t.Observe(13, 15, true, day.AddDays(1)) && t.Finished == day, "stable completion date");
Test(t.Observe(14, 14, false, day) && t.Finished == null && t.Progress == 1, "untick removes completion locally");
Test(t.Observe(12, 16, true, day) && t.Seen.Count == 3 && t.Rate(0, 9), "multi-episode range and title rating");
Test(t.Overlaps(t with { First = 15, Mal = 0, Ani = 0 }) && !t.Overlaps(t with { First = 16, Mal = 0, Ani = 61 }), "range conflict detection");
Test(t.Overlaps(NewTitle()), "reject duplicate target");

var directory = Directory.CreateTempSubdirectory("AnimeSyncarrTest");
try
{
    var store = new Vault(directory.FullName);
    store.Edit(x => x with { Titles = [t], Ani = new("demo", "secret_token") });
    Test(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Join(directory.FullName, "profile.bin"))).Contains("secret_token"), "protected credentials");
    var copy = new Vault(directory.FullName).Current;
    Test(copy.Ani?.Token == "secret_token" && copy.Titles[0].Finished == day && copy.Titles[0].AniSync.Pending(copy.Titles[0]), "restart keeps queue and date");
    Test(!store.Edit(x => { x.Titles.Clear(); return null; }) && store.Current.Titles.Count == 1, "aborted edit isolation");
    File.WriteAllText(Path.Join(directory.FullName, "profile.bin"), "damaged");
    var broken = new Vault(directory.FullName);
    Test(broken.Unavailable && !broken.Current.Live, "damaged storage safely disables tracking");
}
finally { directory.Delete(true); }

var handler = new Fixture();
using var providers = new Providers(handler);
Task Send(bool mal, int score = 9) => providers.Send(mal, "secret", t, score, default);
handler.Add("""{"num_episodes":3,"my_list_status":{"status":"watching","num_episodes_watched":1}}""");
handler.Add("""{"status":"completed","num_episodes_watched":3,"score":9,"finish_date":"2026-12-13"}""");
await Send(true);
var put = handler.Requests.Last();
Test(put.Method == HttpMethod.Put && put.Path == "/v2/anime/50/my_list_status" &&
    put.Body.Contains("num_watched_episodes=3") && put.Body.Contains("finish_date=2026-12-13") &&
    put.Body.Contains("status=completed") && put.Body.Contains("score=9"), "MAL completion and rating fields");
handler.Add("""{"data":{"Media":{"episodes":3,"mediaListEntry":null}}}""");
handler.Add("""{"data":{"SaveMediaListEntry":{"id":88,"progress":3,"status":"COMPLETED","completedAt":{"year":2026}}}}""");
await Send(false);
var vars = JsonNode.Parse(handler.Requests.Last().Body)!["variables"]!;
Test(vars["mediaId"]!.GetValue<int>() == 60 && vars["scoreRaw"]!.GetValue<int>() == 90 && vars["completedAt"]!["day"]!.GetValue<int>() == 13, "AniList progress, date and raw score");
handler.Add("""{"data":{"Media":{"episodes":3,"mediaListEntry":{"id":8,"progress":3,"status":"COMPLETED","completedAt":{"year":2022}}}}}""");
handler.Add("""{"data":{"SaveMediaListEntry":{"id":8}}}""");
await Send(false);
vars = JsonNode.Parse(handler.Requests.Last().Body)!["variables"]!;
Test(vars.AsObject().Count == 2 && vars["id"]!.GetValue<int>() == 8 && vars["scoreRaw"] != null, "score change keeps remote date");
handler.Add("""{"num_episodes":4}""");
await Reject(() => Send(true), "wrong total blocks update");
handler.Add("""{"data":{"Media":{"episodes":null,"mediaListEntry":null}}}""");
await Reject(() => Send(false), "unconfirmed total blocks completion");
handler.Add("""{"errors":[{"message":"secret"}]}""");
await Reject(() => Send(false), "GraphQL errors fail closed without leaking response");
handler.Add("secret", HttpStatusCode.TooManyRequests);
await Reject(() => Send(true), "HTTP rate limit and error redaction");
t = NewTitle();
t.Observe(13, 13, true, day);
handler.Add("""{"num_episodes":3,"my_list_status":{"status":"watching","num_episodes_watched":2}}""");
var before = handler.Requests.Count;
await Send(true, 0);
Test(handler.Requests.Count == before + 1, "preserve higher remote progress");
handler.Add("""{"num_episodes":3}""");
handler.Add("""{"status":"watching","num_episodes_watched":1}""");
await Send(true, 0);
Test(handler.Requests.Last().Body == "status=watching&num_watched_episodes=1", "progress leaves score alone");
handler.Add("""{"access_token":"new","refresh_token":"next","expires_in":3600}""");
var account = await providers.Refresh(new("demo", "old", "client", "refresh"), default);
Test(account.Token == "new" && account.Refresh == "next" && handler.Requests.Last().Body.Contains("grant_type=refresh_token"), "MAL refresh rotation");
handler.Add("""{"title":"Test anime","num_episodes":12}""");
var label = await providers.Inspect(true, "secret", t, default);
Test(label.Contains("Test anime") && label.Contains("mismatch") && handler.Requests.Last().Method == HttpMethod.Get, "read-only title check");
handler.Add("""{"data":{"Viewer":{"name":"alice"}}}""");
var ani = await providers.AniLogin("secret", default);
Test(ani.Name == "alice" && ani.Token == "secret", "AniList token verification");
handler.Add("""{"access_token":"secret","refresh_token":"refresh","expires_in":3600}""");
handler.Add("""{"name":"bob"}""");
var login = await providers.MalLogin(new string('a', 32), "test+code", new string('b', 64), default);
var body = handler.Requests[^2].Body;
Test(login.Name == "bob" && body.Contains("code=test%2Bcode") &&
    body.Contains("redirect_uri=" + Uri.EscapeDataString(Providers.Redirect)) &&
    body.Contains("code_verifier=" + new string('b', 64)), "MAL authorization code exchange and callback");
foreach (var pair in new[] { ("invalid_client", "malClient"), ("invalid_grant", "malGrant"), ("unknown", "malRejected") })
{
    handler.Add(System.Text.Json.JsonSerializer.Serialize(new { error = pair.Item1, message = "sensitive" }), HttpStatusCode.BadRequest);
    try
    {
        await providers.MalLogin(new string('a', 32), "fake", new string('b', 64), default);
        throw new InvalidOperationException("MAL failure expected");
    }
    catch (ServiceError ex)
    {
        Test(ex.LoginError == pair.Item2 && !ex.Message.Contains("sensitive"), "safe MAL diagnostic " + pair.Item2);
    }
}
var workerDir = Directory.CreateTempSubdirectory("AnimeSyncarrWorker");
try
{
    var vault = new Vault(workerDir.FullName);
    var user = Guid.NewGuid();
    var title = NewTitle();
    vault.Edit(p => p with { User = user, Titles = [title], Live = true, Mal = new("mal", "secret"), Ani = new("ani", "secret") });
    var data = DispatchProxy.Create<IUserDataManager, EventSourceStub>();
    var sessions = DispatchProxy.Create<ISessionManager, EventSourceStub>();
    var fixture = new Fixture();
    fixture.Add("""{"num_episodes":3}""");
    fixture.Add("""{"status":"watching","num_episodes_watched":2}""");
    fixture.Add("""{"data":{"Media":{"episodes":3,"mediaListEntry":null}}}""");
    fixture.Add("""{"data":{"SaveMediaListEntry":{"id":123,"progress":2,"status":"CURRENT"}}}""");
    using var api = new Providers(fixture);
    using var gate = new SyncLock();
    using var worker = new Tracker(vault, sessions, data, api, gate, NullLogger<Tracker>.Instance);
    await worker.StartAsync(default);
    var events = (EventSourceStub)data;
    var tick = new UserDataSaveEventArgs
    {
        UserId = Guid.NewGuid(), SaveReason = UserDataSaveReason.TogglePlayed,
        Item = new Episode { SeasonId = title.Season, IndexNumber = 14 },
        UserData = new UserItemData { Key = "test-episode", Played = true }
    };
    events.Saved!(data, tick);
    Test(vault.Current.Titles[0].Progress == 0 && vault.LastTick(user) == null, "other user's tick is ignored");
    tick.UserId = user;
    events.Saved!(data, tick);
    Test(vault.Current.Titles[0].Progress == 2, "tick becomes relative progress");
    Test(vault.LastTick(user)?.Episode == 14 && vault.LastTick(Guid.NewGuid()) == null, "manual tick visible only for selected profile");
    for (int i = 0; i < 100 && vault.Current.Titles[0].AniSync.Progress != 2; i++) await Task.Delay(100);
    await worker.StopAsync(default);
    var sent = vault.Current.Titles[0];
    Test(sent.MalSync.Progress == 2 && sent.AniSync.Progress == 2, "background worker delivered to both services");
    Test(sent.MalSync.Message == "Synced episode 2" && sent.AniSync.Message == "Synced episode 2", "per-service receipts show the sent episode");
    Test(fixture.Requests.Count == 4 && fixture.Requests[1].Body.Contains("num_watched_episodes=2") &&
        JsonNode.Parse(fixture.Requests[3].Body)!["variables"]!["progress"]!.GetValue<int>() == 2, "watched tick produces MAL and AniList writes");
}
finally { workerDir.Delete(true); }
var discovery = new SeasonInfo(Guid.NewGuid(), "Discovery fixture", 1, 444, 501, 601, 1, 6);
var dataset = """
{"version":2,"anime":[
  {"anidb_id":101,"tvdb_id":444,"last":{"regular":12},"episodes":[{"kind":"regular","start":1,"end":12,"tvdb":[{"season":1,"episode":1}]}]},
  {"anidb_id":102,"tvdb_id":444,"last":{"regular":10},"episodes":[{"kind":"regular","start":1,"end":10,"tvdb":[{"season":1,"episode":13}]}]},
  {"anidb_id":103,"tvdb_id":444,"last":{"regular":5},"episodes":[{"kind":"regular","start":1,"end":5,"tvdb":[{"season":2,"episode":1,"default":true}]}]}
],"entries":[
  {"anilist_id":501,"ids":{"mal":[601]},"parts":[{"anidb_id":101,"kind":"regular"}]},
  {"anilist_id":502,"ids":{"mal":[602]},"parts":[{"anidb_id":102,"kind":"regular"}]},
  {"anilist_id":503,"ids":{"mal":[603]},"parts":[{"anidb_id":103,"kind":"regular"}]}
]}
""";
var idx = TvIndex.Parse(Encoding.UTF8.GetBytes(dataset));
var options = Matcher.Suggest(discovery, idx);
var refs = new List<AnimeRef> { new(501, 601, 12), new(502, 602, 10) };
var matched = Matcher.Confirm(discovery, options, refs, true);
Test(matched.Count == 2 && matched[1].First == 13 && matched[1].Mal == 602, "TVDB split season with consecutive ranges");
Test(Matcher.Confirm(discovery with { Ani = 999 }, options, refs, true).Count == 0, "conflicting provider IDs need review");
Test(Matcher.Suggest(discovery with { Number = 2, Ani = 0, Mal = 0 }, idx).Count == 0, "default TVDB guesses ignored");
Test(Matcher.Suggest(discovery with { Number = 0 }, idx).Count == 0, "specials excluded");
Test(Matcher.Confirm(discovery, options, [new(501,601,11),refs[1]], true).Count == 0, "reject count discrepancies");
Test(Matcher.Confirm(discovery, options, [refs[0]], true).Count == 0, "no partial split mapping");
var direct = Matcher.Suggest(discovery with { Tvdb = 0, Ani = 0 }, idx);
Test(Matcher.Confirm(discovery, direct, refs, true).Single().Count == 12, "MAL only fills both IDs and full count on incomplete library");
Test(Matcher.Confirm(discovery with { Max = 13 }, direct, refs, true).Count == 0, "extra local episodes need review");
Test(Matcher.Confirm(discovery, direct, [refs[0],new(504,601,12)], true).Count == 0, "ambiguous MAL cross-reference blocked");
var abyss = new SeasonInfo(Guid.NewGuid(), "Abyss", 2, 326109, 0, 36862, 1, 12,
    "Made in Abyss: The Golden City of the Scorching Sun");
var tvAbyss = new Candidate(1, new(114745, 41084, 12));
var abyssEntry = tvAbyss.Anime with { English = abyss.Label, Format = "TV" };
var movie = new AnimeRef(100643, 36862, 1, "Made in Abyss: Dawn of the Deep Soul", Format: "MOVIE");
Test(Matcher.Confirm(abyss, [tvAbyss], [abyssEntry, movie], true).Single().Mal == 41084, "exact TV title recovers stale film ID");
Test(Matcher.Confirm(abyss with { Label = "Made in Abyss" }, [tvAbyss], [abyssEntry], true).Count == 0, "partial title cannot override IDs");
Test(Matcher.Confirm(abyss with { Label = "Season 2" }, [tvAbyss], [abyssEntry], true).Count == 0, "generic label cannot override IDs");
Test(Matcher.Confirm(abyss with { Max = 1 }, Matcher.Suggest(abyss, new()), [movie], true, out var filmReason).Count == 0 &&
    filmReason.Contains("film"), "direct film ID blocked even with one local episode");
Test(Matcher.Confirm(abyss, [tvAbyss], [abyssEntry with { Count = 0 }], true, out var missingReason).Count == 0 &&
    missingReason.Contains("total"), "unknown totals explained");
Test(Matcher.Confirm(abyss with { Min = 2 }, [tvAbyss], [abyssEntry], true, out var offsetReason).Count == 0 &&
    offsetReason.Contains("E2"), "offset diagnostic");
var mushoku = new SeasonInfo(Guid.NewGuid(), "Mushoku", 3, 371310, 0, 0, 1, 14, "Mushoku Tensei III: Jobless Reincarnation");
var incomplete = new Candidate(1, new(178789, 59193, 12), true);
var third = new AnimeRef(178789, 59193, 14, "Mushoku Tensei: Jobless Reincarnation Season 3", Format: "TV");
Test(Matcher.Confirm(mushoku, [incomplete], [third], true).Single().Count == 14, "catalog count and verified third season label");
Test(Matcher.Confirm(mushoku with { Label = "Mushoku Tensei II: Jobless Reincarnation" }, [incomplete], [third], true).Count == 0,
    "wrong Roman numeral blocked");
Test(Matcher.Confirm(mushoku, [incomplete, options[1]], [third,refs[1]], true).Count == 0, "estimated split boundary rejected");
Test(Matcher.Confirm(mushoku with { Max = 15 }, [incomplete], [third], true).Count == 0, "extra episode still blocked");
if (args.Contains("--check-catalog"))
{
    var published = TvIndex.Parse(File.ReadAllBytes("animap.json"));
    Test(published.Find(389597,1).Single().Anime == new AnimeRef(151807,52299,12), "published TVDB index");
    using var liveCatalog = new DiscoveryCatalog();
    var bleach = new SeasonInfo(Guid.NewGuid(), "Bleach", 17, 74796, 0, 269, 1, 50, "Bleach: Thousand-Year Blood War");
    var requests = new[] { abyss, mushoku, bleach }.SelectMany(s => Matcher.Suggest(s, published)).Select(c => c.Anime);
    var lookup = await liveCatalog.Resolve(requests.Append(new(0,52299)).Append(new(16498,0)), default);
    Test(lookup.Any(r => r is { Ani:151807, Mal:52299, Count:12 }) && lookup.Any(r => r is { Ani:16498, Mal:16498, Count:25 }),
        "anonymous AniList batch queries by both ID types");
    List<Title> FromCatalog(SeasonInfo s) => Matcher.Confirm(s, Matcher.Suggest(s, published), lookup, true);
    Test(FromCatalog(abyss).Single() is { Mal:41084, Ani:114745, Count:12 }, "live Made in Abyss season 2");
    Test(FromCatalog(mushoku).Single() is { Mal:59193, Ani:178789, Count:14 }, "live Mushoku Tensei III");
    Test(FromCatalog(bleach).Select(t => (t.First,t.Count,t.Mal)).SequenceEqual([(1,13,41467),(14,13,53998),(27,14,56784),(41,10,60636)]),
        "live Bleach TYBW four parts despite original series ID");
}
Console.WriteLine($"{passed} checks passed");

public class EventSourceStub : DispatchProxy
{
    public EventHandler<UserDataSaveEventArgs>? Saved;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "add_UserDataSaved") Saved += (EventHandler<UserDataSaveEventArgs>)args![0]!;
        if (method?.Name == "remove_UserDataSaved") Saved -= (EventHandler<UserDataSaveEventArgs>)args![0]!;
        return null;
    }
}

sealed class Fixture : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _replies = new();
    public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];
    public void Add(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        _replies.Enqueue(new(code) { Content = new StringContent(json) });
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri.Scheme != "https" || uri.Host is not ("myanimelist.net" or "api.myanimelist.net" or "graphql.anilist.co")
            || uri.Query.Contains("secret")) throw new Exception("Unexpected destination");
        if (uri.Host != "myanimelist.net" && request.Headers.Authorization?.Parameter != "secret") throw new Exception("Missing bearer token");
        Requests.Add((request.Method, uri.AbsolutePath, request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct)));
        return _replies.Dequeue();
    }
}
