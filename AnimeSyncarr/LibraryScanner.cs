using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AnimeSyncarr;

public record ScanOptions(Guid User, Guid Library, bool Automatic, bool Import);
public record ScanReview(Guid Season, string Name, string Reason, int Ani, int Mal, int First = 1, int Count = 0);
public record ScanReport(Guid User, Guid Library, string Message, bool Busy, List<ScanReview> Review);

public sealed class LibraryScanner(Vault vault, ILibraryManager library, IUserManager users, IUserDataManager history,
    DiscoveryCatalog catalog, ILogger<LibraryScanner> logger) : BackgroundService
{
    private volatile ScanReport? _report;
    private long _changeDue;
    private int _requested;
    private DateTimeOffset _next = DateTimeOffset.UtcNow.AddSeconds(30);

    public ScanReport? Report(Profile profile) => _report is { } report && report.User == profile.User &&
        report.Library == profile.Scan?.Library ? report : null;

    public List<CollectionFolder> Libraries(Guid id)
    {
        if (id == Guid.Empty || users.GetUserById(id) is not User user) return [];
        return library.GetUserRootFolder().GetChildren(user, true).OfType<CollectionFolder>()
            .Where(f => f.PhysicalLocations.Length > 0).OrderBy(f => f.Name).ToList();
    }

    public void Queue(ScanOptions options)
    {
        _report = new(options.User, options.Library, "Scan queued", true, []);
        Interlocked.Exchange(ref _requested, 1);
    }

    private void Changed(object? sender, ItemChangeEventArgs e)
    {
        if (vault.Current.Scan?.Automatic == true && e.Item is Season or Series or Episode)
            Interlocked.Exchange(ref _changeDue, Environment.TickCount64 + 60000);
    }

    private void MetadataChanged(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Season or Series) Changed(sender, e);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        library.ItemAdded += Changed;
        library.ItemUpdated += MetadataChanged;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            while (await timer.WaitForNextTickAsync(ct))
            {
                var p = vault.Current;
                var opt = p.Scan;
                if (opt == null || opt.User != p.User || p.User == Guid.Empty) continue;
                var due = Interlocked.Read(ref _changeDue);
                bool automatic = opt.Automatic && (DateTimeOffset.UtcNow >= _next || due != 0 && Environment.TickCount64 >= due);
                if (Interlocked.Exchange(ref _requested, 0) == 0 && !automatic) continue;
                Interlocked.CompareExchange(ref _changeDue, 0, due);
                _next = DateTimeOffset.UtcNow.AddHours(6);
                _report = new(p.User, opt.Library, "Checking Jellyfin metadata…", true, []);
                try { _report = await Scan(p, opt, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Anime Syncarr discovery stopped ({Reason})", ex.GetType().Name);
                    string reason = ex is ServiceError safe ? safe.Message : ex is HttpRequestException or TaskCanceledException ?
                        "Could not reach the metadata catalog. Check outbound HTTPS and retry." :
                        "Library scan failed. Check Jellyfin logs, library access and metadata.";
                    _report = new(p.User, opt.Library, reason, false, []);
                }
            }
        }
        finally
        {
            library.ItemAdded -= Changed;
            library.ItemUpdated -= MetadataChanged;
        }
    }

    private static int Id(BaseItem item, params string[] names)
    {
        foreach (string name in names)
            if (item.ProviderIds.TryGetValue(name, out string? raw) && int.TryParse(raw, out int id) && id > 0) return id;
        return 0;
    }

    internal static List<Episode> Episodes(Season season, User user) =>
        season.GetEpisodes(user, new DtoOptions(true), false).OfType<Episode>()
            .Where(e => !e.IsVirtualItem && e.SeasonId == season.Id && e.IndexNumber > 0).ToList();

    private async Task<ScanReport> Scan(Profile profile, ScanOptions opt, CancellationToken ct)
    {
        var folder = Libraries(opt.User).Find(f => f.Id == opt.Library);
        if (folder == null || users.GetUserById(opt.User) is not User user)
            throw new ServiceError("The selected library is unavailable to the tracking user.");
        var items = folder.GetItemList(new InternalItemsQuery(user)
        {
            Recursive = true, IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Season],
            GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false
        });
        var shows = items.OfType<Series>().DistinctBy(s => s.Id).ToDictionary(s => s.Id);
        var seasons = items.OfType<Season>().Where(s => s.IndexNumber > 0).DistinctBy(s => s.Id).ToDictionary(s => s.Id);
        var mapped = profile.Titles.Select(t => t.Season).ToHashSet();
        int existing = 0, excluded = 0, empty = 0;
        List<SeasonInfo> pending = [];
        List<ScanReview> review = [];
        foreach (var season in seasons.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (mapped.Contains(season.Id)) { existing++; continue; }
            if (profile.Excluded.Contains(season.Id)) { excluded++; continue; }
            var eps = Episodes(season, user);
            if (eps.Count == 0) { empty++; continue; }
            if (!shows.TryGetValue(season.SeriesId, out var show) && !shows.TryGetValue(season.ParentId, out show))
            {
                review.Add(new(season.Id, season.SeriesName + " · " + season.Name, "Series outside scan scope", 0, 0));
                continue;
            }
            int number = season.IndexNumber!.Value;
            int ani = Id(season, "AniList"), mal = Id(season, "MyAnimeList", "MAL");
            if (number == 1 && ani == 0 && mal == 0)
            {
                ani = Id(show, "AniList");
                mal = Id(show, "MyAnimeList", "MAL");
            }
            int tv = Id(show, "Tvdb", "TheTVDB");
            string name = show.Name + " · " + season.Name;
            if (ani == 0 && mal == 0 && tv == 0)
            {
                review.Add(new(season.Id, name, "No usable provider IDs", 0, 0));
                continue;
            }
            pending.Add(new(season.Id, name, number, tv, ani, mal,
                eps.Min(e => e.IndexNumber!.Value), eps.Max(e => e.IndexNumberEnd ?? e.IndexNumber!.Value), season.Name));
        }

        var index = new TvIndex();
        bool offline = false;
        if (pending.Any(s => s.Tvdb > 0))
        {
            try { index = await catalog.Index(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("TVDB cross-reference unavailable ({Reason})", ex.GetType().Name);
                offline = true;
            }
        }
        var groups = pending.Select(s => (Info: s, Choices: Matcher.Suggest(s, index))).ToList();
        _report = new(opt.User, opt.Library, $"Checking IDs for {groups.Count} seasons…", true, []);
        var rows = await catalog.Resolve(groups.SelectMany(g => g.Choices.Select(c => c.Anime)), ct);
        var proposed = new List<(SeasonInfo Info, List<Title> Titles)>();
        foreach (var (info, choices) in groups)
        {
            var matches = Matcher.Confirm(info, choices, rows, profile.Mal != null, out var reason);
            if (matches.Count == 0)
            {
                var candidates = choices.SelectMany(c => Matcher.Lookup(c.Anime, rows)
                    .Where(r => r.Format != "MOVIE").Select(r => (c.First, Row: r))).ToList();
                string details = $"{reason} · S{info.Number} E{info.Min}–{info.Max}";
                if (candidates.Count == 0)
                    review.Add(new(info.Season, info.Name, details, 0, 0));
                foreach (var (first, row) in candidates)
                {
                    string label = row.English ?? row.Romaji ?? $"AniList {row.Ani}";
                    string total = row.Count > 0 ? $"{row.Count} episodes" : "total unknown";
                    review.Add(new(info.Season, info.Name, $"{details} · Check {label} (E{first}, {total})",
                        row.Ani, row.Mal, first, row.Count));
                }
                continue;
            }
            proposed.Add((info, matches));
        }
        var all = proposed.SelectMany(x => x.Titles).ToList();
        var repeatedAni = all.GroupBy(t => t.Ani).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var repeatedMal = all.GroupBy(t => t.Mal).Where(g => g.Count() > 1 && g.Key > 0).Select(g => g.Key).ToHashSet();
        List<Title> ready = [];
        foreach (var (info, titles) in proposed)
        {
            ct.ThrowIfCancellationRequested();
            if (titles.Any(t => repeatedAni.Contains(t.Ani) || repeatedMal.Contains(t.Mal) || profile.Titles.Any(t.Overlaps)))
            {
                review.Add(new(info.Season, info.Name, "Duplicate service ID", 0, 0));
                continue;
            }
            if (opt.Import)
            {
                var eps = Episodes(seasons[info.Season], user);
                var watched = history.GetUserDataBatch(eps, user);
                var today = DateOnly.FromDateTime(DateTime.Now);
                foreach (var ep in eps)
                    if (watched.TryGetValue(ep.Id, out var state) && state.Played)
                        foreach (var t in titles)
                            t.Observe(ep.IndexNumber!.Value, ep.IndexNumberEnd ?? ep.IndexNumber.Value, true, today);
            }
            ready.AddRange(titles);
        }

        int added = 0;
        ct.ThrowIfCancellationRequested();
        if (ready.Count > 0) vault.Edit(current =>
        {
            if (current.User != opt.User || current.Scan != opt || current.Mal?.Name != profile.Mal?.Name ||
                current.Ani?.Name != profile.Ani?.Name) return null;
            foreach (var batch in ready.GroupBy(t => t.Season))
            {
                if (current.Excluded.Contains(batch.Key) || current.Titles.Any(t => t.Season == batch.Key) ||
                    batch.Any(t => current.Titles.Any(t.Overlaps))) continue;
                if (current.Titles.Count + batch.Count() > 1000)
                {
                    review.Add(new(batch.Key, batch.First().Name, "Mapping limit reached", 0, 0));
                    continue;
                }
                current.Titles.AddRange(batch);
                added += batch.Count();
            }
            return added > 0 ? current : null;
        });
        string note = offline ? " TVDB catalog unavailable. Only direct IDs were checked." : "";
        int unresolved = review.Select(r => r.Season).Distinct().Count();
        string summary = $"Checked {seasons.Count} regular season{(seasons.Count == 1 ? "" : "s")} · " +
            $"{added} mapping{(added == 1 ? "" : "s")} added · {unresolved} for review · " +
            $"{existing} already mapped · {excluded} excluded · {empty} without local numbered episodes.{note}";
        return new(opt.User, opt.Library, summary, false, review);
    }
}
