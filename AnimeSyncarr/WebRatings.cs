using System.Text;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AnimeSyncarr;

// Modify only the in-memory HTML response. Jellyfin owns the on-disk web client.
public sealed class WebRatingsFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (HttpContext ctx, RequestDelegate forward) =>
        {
            var request = ctx.Request;
            string path = request.Path.Value ?? "";
            if (!HttpMethods.IsGet(request.Method) ||
                !(path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase) ||
                  path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)))
            {
                await forward(ctx);
                return;
            }

            // Static files may otherwise return compressed, partial or cached HTML.
            foreach (string key in new[] { "Accept-Encoding", "If-None-Match", "If-Modified-Since", "Range" })
                request.Headers.Remove(key);
            var response = ctx.Response;
            var original = response.Body;
            using var buffer = new MemoryStream();
            response.Body = buffer;
            try { await forward(ctx); }
            finally { response.Body = original; }

            if (!response.HasStarted && response.StatusCode == 200 && response.Headers.ContentEncoding.Count == 0 &&
                response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
            {
                const string script = "<script defer src=\"../AnimeSyncarr/Web/ratings.js\"></script>";
                string html = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
                int index = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                if (index >= 0 && !html.Contains(script, StringComparison.Ordinal))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(html.Insert(index, script));
                    response.Headers.Remove("ETag");
                    response.Headers.Remove("Last-Modified");
                    response.Headers.CacheControl = "no-store";
                    response.ContentLength = bytes.Length;
                    await original.WriteAsync(bytes, ctx.RequestAborted);
                    return;
                }
            }
            buffer.Position = 0;
            await buffer.CopyToAsync(original, ctx.RequestAborted);
        });
        next(app);
    };
}

[ApiController]
[Authorize]
[Route("AnimeSyncarr/Web")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WebRatingsController(Vault vault, ISessionManager sessions, ILibraryManager library, IUserManager users, SyncLock gate) : ControllerBase
{
    // Jellyfin 12 user tokens carry these claims. Never accept a target user ID from the browser.
    private bool Owns(Profile profile) => profile.User != Guid.Empty &&
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id == profile.User;

    [AllowAnonymous]
    [HttpGet("ratings.js")]
    public IActionResult Script() => File(typeof(WebRatingsController).Assembly
        .GetManifestResourceStream("AnimeSyncarr.ratings.js")!, "text/javascript; charset=utf-8");

    [NonAction]
    public static bool Complete(IReadOnlyList<Title> parts) =>
        parts.Count > 0 && parts.All(t => t.Finished.HasValue && t.Seen.Count == t.Count);

    // A manual mapping might cover only the first part of a split season.
    // Never prompt for a whole season while local numbered episodes are unmapped.
    private bool AllWatched(Title[] parts, Guid userId)
    {
        if (!Complete(parts) || users.GetUserById(userId) is not { } user ||
            library.GetItemById<Season>(parts[0].Season, user) is not Season season) return false;
        var covered = parts.SelectMany(t => t.Seen.Select(n => t.First + n - 1)).ToHashSet();
        foreach (var ep in LibraryScanner.Episodes(season, user))
        {
            int first = ep.IndexNumber!.Value;
            int last = ep.IndexNumberEnd ?? first;
            if (last < first || last - first >= covered.Count ||
                !Enumerable.Range(first, last - first + 1).All(covered.Contains)) return false;
        }
        return true;
    }

    private object Summary(Title[] parts, Guid userId) => new
    {
        Complete = AllWatched(parts, userId),
        Parts = parts.Select(t => new { t.Key, t.Name, t.First, t.Count, t.Score, t.Ratings, Watched = t.Seen.Count })
    };

    [HttpGet("Season/{id:guid}")]
    public IActionResult SeasonInfo(Guid id)
    {
        var p = vault.Current;
        if (!Owns(p)) return Ok(new { Enabled = false });
        var parts = p.Titles.Where(t => t.Season == id).OrderBy(t => t.First).ToArray();
        if (parts.Length == 0 || library.GetItemById<Season>(id, p.User) == null) return Ok(new { Enabled = false });
        return Ok(new { Enabled = true, Season = Summary(parts, p.User), p.Prompts });
    }

    [HttpGet("Playing")]
    public IActionResult Playing()
    {
        var p = vault.Current;
        string? device = User.FindFirst("Jellyfin-DeviceId")?.Value;
        if (!Owns(p) || string.IsNullOrEmpty(device) || (!p.Prompts.Episodes && !p.Prompts.Seasons))
            return Ok(new { Enabled = false });
        var session = sessions.Sessions.FirstOrDefault(s => s.UserId == p.User && s.DeviceId == device);
        if (session?.FullNowPlayingItem is not Episode ep || session.NowPlayingItem?.Id != ep.Id ||
            ep.IndexNumber is not int first || library.GetItemById<Episode>(ep.Id, p.User) == null)
            return Ok(new { Enabled = false, Waiting = true });
        var parts = p.Titles.Where(t => t.Season == ep.SeasonId).OrderBy(t => t.First).ToArray();
        int last = ep.IndexNumberEnd ?? first;
        var targets = parts.Where(t => first < t.First + t.Count && last >= t.First)
            .SelectMany(t => Enumerable.Range(Math.Max(first, t.First),
                Math.Min(last, t.First + t.Count - 1) - Math.Max(first, t.First) + 1)
                .Select(n => new { t.Key, Number = n, Episode = n - t.First + 1, Score = t.Ratings.GetValueOrDefault(n - t.First + 1) }))
            .ToArray();
        if (targets.Length == 0) return Ok(new { Enabled = false });
        return Ok(new
        {
            Enabled = true, ep.Id, ep.SeasonId, ep.RunTimeTicks, p.Prompts, p.Threshold,
            Season = Summary(parts, p.User), Targets = targets,
            CanFinish = parts.All(t => Enumerable.Range(1, t.Count).All(n =>
                t.Seen.Contains(n) || (n + t.First - 1 >= first && n + t.First - 1 <= last)))
        });
    }

    [HttpPost("Rate")]
    public async Task<IActionResult> Rate(Rating rating, CancellationToken ct)
    {
        if (!Owns(vault.Current)) return Forbid();
        await gate.WaitAsync(ct);
        try
        {
            var p = vault.Current;
            if (!Owns(p)) return Forbid();
            var t = p.Titles.Find(x => x.Key == rating.Key);
            if (t == null || library.GetItemById<Season>(t.Season, p.User) == null) return NotFound();
            bool saved = vault.Edit(current =>
            {
                if (!Owns(current)) return null;
                var target = current.Titles.Find(x => x.Key == rating.Key);
                if (target == null || (rating.Episode == 0 && !AllWatched(current.Titles.Where(x => x.Season == target.Season).ToArray(), current.User)))
                    return null;
                return target.Rate(rating.Episode, rating.Score) ? current : null;
            });
            return saved ? Ok(new { Saved = true }) : BadRequest();
        }
        finally { gate.Release(); }
    }
}
