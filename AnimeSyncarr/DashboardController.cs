using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Jellyfin.Data.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AnimeSyncarr;

public record Settings(Guid User, int Threshold, bool Live);
public record MapRequest(Guid Season, int First, int Count, int Mal, int Ani, bool Import);
public record Rating(Guid Key, int Episode, int Score);
public record Login(string? Token, string? Client, string? Code, string? Verifier);

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("AnimeSyncarr")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AnimeSyncarrController(Vault vault, SyncLock gate, Providers services, IUserManager users,
    ILibraryManager library, IUserDataManager data) : ControllerBase
{
    private ObjectResult Failure(int status, string reason) => StatusCode(status, new { AnimeSyncarrError = reason });

    [HttpGet]
    public IActionResult Status()
    {
        var p = vault.Current;
        return Ok(new
        {
            vault.Unavailable,
            p.User,
            p.Threshold,
            p.Live,
            Mal = p.Mal?.Name,
            Ani = p.Ani?.Name,
            Users = users.GetUsers().Select(u => new { u.Id, Name = u.Username }),
            Titles = p.Titles.Select(t => new
            {
                t.Key,
                t.Name,
                t.First,
                t.Count,
                t.Mal,
                t.Ani,
                t.Seen,
                t.Ratings,
                t.Progress,
                t.Score,
                Finished = t.Finished?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                MalState = Describe(t, t.MalSync, p.Mal),
                AniState = Describe(t, t.AniSync, p.Ani)
            })
        });
    }

    private static string Describe(Title t, Delivery d, Account? a) =>
        a == null ? "Disconnected" : d.Pending(t) ? d.Failures > 0 ? d.Message! : "Queued" : d.Message ?? "Ready";

    [HttpGet("Search")]
    public IActionResult Search([FromQuery] string q)
    {
        var user = users.GetUserById(vault.Current.User);
        if (user == null || string.IsNullOrWhiteSpace(q) || q.Length > 120) return BadRequest();
        var shows = library.GetItemList(new InternalItemsQuery(user)
        {
            Recursive = true,
            IncludeItemTypes = [BaseItemKind.Series],
            SearchTerm = q.Trim(),
            Limit = 20
        }).OfType<Series>();
        return Ok(shows.SelectMany(s => s.GetSeasons(user, new DtoOptions(true)).OfType<Season>()
            .Select(season => new { season.Id, Name = $"{s.Name} ({s.ProductionYear}) · {season.Name}" })).ToArray());
    }

    [HttpPost("Settings")]
    public Task<IActionResult> Configure(Settings request, CancellationToken ct) => Locked(() =>
    {
        if (request.User == Guid.Empty || users.GetUserById(request.User) == null) return Failure(400, "user");
        if (request.Threshold is < 1 or > 100) return Failure(400, "threshold");
        var p = vault.Current;
        if (request.User != p.User && (p.Titles.Count != 0 || p.Mal != null || p.Ani != null))
            return Failure(409, "boundUser");
        // Save the local profile even when a client asks for live sync before linking.
        bool live = request.Live && (p.Mal != null || p.Ani != null);
        vault.Edit(x => x with { User = request.User, Threshold = request.Threshold, Live = live });
        return Ok(new { Live = live });
    }, ct);

    [HttpPost("Map")]
    public Task<IActionResult> Map(MapRequest r, CancellationToken ct) => Locked(() =>
    {
        var p = vault.Current;
        var user = users.GetUserById(p.User);
        if (user == null || r.First is < 1 or > 100000 || r.Count is < 1 or > 5000 ||
            r.Mal < 0 || r.Ani < 0 || (r.Mal == 0 && r.Ani == 0) ||
            library.GetItemById<Season>(r.Season, user) is not Season season) return BadRequest();
        var title = new Title(Guid.NewGuid(), r.Season, $"{season.SeriesName} · {season.Name}", r.First, r.Count, r.Mal, r.Ani);
        if (p.Titles.Count >= 1000 || p.Titles.Any(title.Overlaps))
            return Failure(409, "duplicateMap");
        if (r.Import)
        {
            var episodes = season.GetEpisodes(user, new DtoOptions(true), false).OfType<Episode>()
                .Where(e => e.SeasonId == r.Season && e.IndexNumber.HasValue).ToList();
            var history = data.GetUserDataBatch(episodes, user);
            foreach (var ep in episodes)
                if (history.TryGetValue(ep.Id, out var item) && item.Played)
                    title.Observe(ep.IndexNumber!.Value, ep.IndexNumberEnd ?? ep.IndexNumber.Value, true, DateOnly.FromDateTime(DateTime.Now));
        }
        vault.Edit(x => { x.Titles.Add(title); return x; });
        return Ok();
    }, ct);

    [HttpGet("Verify/{key:guid}")]
    public async Task<IActionResult> Verify(Guid key, CancellationToken ct)
    {
        var p = vault.Current;
        var title = p.Titles.Find(t => t.Key == key);
        if (title == null) return NotFound();
        List<string> reports = [];
        foreach (var mal in new[] { true, false })
        {
            var account = mal ? p.Mal : p.Ani;
            if (account == null || (mal ? title.Mal : title.Ani) == 0) continue;
            try { reports.Add(await services.Inspect(mal, account.Token, title, ct)); }
            catch (ServiceError e) { reports.Add((mal ? "MAL · " : "AniList · ") + e.Message); }
            catch (Exception) when (!ct.IsCancellationRequested) { reports.Add("Could not contact the service."); }
        }
        if (reports.Count == 0) reports.Add("Link a service that has an ID for this mapping.");
        return Ok(reports);
    }

    [HttpPost("Rate")]
    public Task<IActionResult> Rate(Rating r, CancellationToken ct) => Locked(() =>
        vault.Edit(p => p.Titles.Find(t => t.Key == r.Key)?.Rate(r.Episode, r.Score) == true ? p : null)
            ? Ok() : BadRequest(), ct);

    [HttpPost("Remove/{key:guid}")]
    public Task<IActionResult> Remove(Guid key, CancellationToken ct) => Locked(() =>
        vault.Edit(p => p.Titles.RemoveAll(t => t.Key == key) > 0 ? p : null) ? Ok() : NotFound(), ct);

    [HttpPost("Retry/{key:guid}")]
    public Task<IActionResult> Retry(Guid key, CancellationToken ct) => Locked(() =>
        vault.Edit(p =>
        {
            var t = p.Titles.Find(t => t.Key == key);
            if (t == null) return null;
            if (t.MalSync.Failures > 0) t.MalSync.Reset();
            if (t.AniSync.Failures > 0) t.AniSync.Reset();
            return p;
        }) ? Ok() : NotFound(), ct);

    [HttpPost("Connect/{service}")]
    [RequestSizeLimit(32768)]
    public async Task<IActionResult> Connect(string service, Login input, CancellationToken ct)
    {
        bool mal = service == "mal";
        var user = vault.Current.User;
        if (vault.Unavailable) return Failure(503, "storage");
        if (user == Guid.Empty || users.GetUserById(user) == null) return Failure(409, "user");
        if (!mal && service != "ani") return BadRequest();
        Account a;
        try
        {
            if (mal && input.Client is { Length: 32 } && input.Client.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && input.Code is { Length: > 0 } &&
                input.Verifier is { Length: >= 43 and <= 128 })
                a = await services.MalLogin(input.Client, input.Code, input.Verifier, ct);
            else if (!mal && input.Token is { Length: > 0 } && !input.Token.Any(char.IsWhiteSpace))
                a = await services.AniLogin(input.Token, ct);
            else return Failure(400, mal ? "malInput" : "aniInput");
        }
        catch (ServiceError e)
        {
            return Failure(400, e.LoginError ?? (mal ? "malRejected" : "aniRejected"));
        }
        catch (HttpRequestException) { return Failure(502, "unreachable"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Failure(504, "timeout"); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Failure(502, "providerReply");
        }
        return await Locked(() =>
        {
            if (vault.Current.User != user) return Failure(409, "changedUser");
            vault.Edit(p =>
            {
                foreach (var t in p.Titles)
                {
                    var d = mal ? t.MalSync : t.AniSync;
                    d.Reset();
                    d.Progress = d.Score = 0;
                }
                return mal ? p with { Mal = a, Live = false } : p with { Ani = a, Live = false };
            });
            return Ok();
        }, ct);
    }

    [HttpPost("Disconnect/{service}")]
    public Task<IActionResult> Disconnect(string service, CancellationToken ct) => Locked(() =>
    {
        if (service is not ("mal" or "ani")) return BadRequest();
        vault.Edit(p => service == "mal" ? p with { Mal = null, Live = false } : p with { Ani = null, Live = false });
        return Ok();
    }, ct);

    private async Task<IActionResult> Locked(Func<IActionResult> action, CancellationToken ct)
    {
        if (vault.Unavailable) return Failure(503, "storage");
        await gate.WaitAsync(ct);
        try { return action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return Failure(503, "write");
        }
        finally { gate.Release(); }
    }
}
