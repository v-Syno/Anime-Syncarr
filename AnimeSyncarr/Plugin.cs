using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AnimeSyncarr;

public sealed class Plugin(MediaBrowser.Common.Configuration.IApplicationPaths paths,
    MediaBrowser.Model.Serialization.IXmlSerializer xml)
    : BasePlugin<BasePluginConfiguration>(paths, xml), IHasWebPages
{
    public override Guid Id => new("2dbaf87a-19a9-499d-a18a-31faee35a277");
    public override string Name => "Anime Syncarr";
    public override string Description => "Track anime on MyAnimeList and AniList.";
    public IEnumerable<PluginPageInfo> GetPages() =>
        [new() { Name = "Anime Syncarr", EmbeddedResourcePath = "AnimeSyncarr.dashboard.html",
            EnableInMainMenu = true, MenuIcon = "star", MenuSection = "server" }];
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<Vault>();
        services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, WebRatingsFilter>();
        services.AddSingleton(_ => new Providers(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }));
        services.AddSingleton<SyncLock>();
        services.AddHostedService<Tracker>();
        services.AddSingleton(_ => new DiscoveryCatalog());
        services.AddSingleton<LibraryScanner>();
        services.AddHostedService(sp => sp.GetRequiredService<LibraryScanner>());
    }
}

public sealed class SyncLock : SemaphoreSlim
{
    public SyncLock() : base(1, 1) { }
}

public sealed class Tracker(Vault vault, ISessionManager sessions, IUserDataManager data, Providers providers,
    SyncLock syncLock, ILogger<Tracker> logger) : BackgroundService
{
    public override Task StartAsync(CancellationToken ct)
    {
        sessions.PlaybackProgress += Played;
        sessions.PlaybackStopped += Played;
        data.UserDataSaved += Saved;
        return base.StartAsync(ct);
    }

    public override Task StopAsync(CancellationToken ct)
    {
        sessions.PlaybackProgress -= Played;
        sessions.PlaybackStopped -= Played;
        data.UserDataSaved -= Saved;
        return base.StopAsync(ct);
    }

    private void Played(object? sender, PlaybackProgressEventArgs e)
    {
        var p = vault.Current;
        if (p.User == Guid.Empty || e.IsAutomated || e.Item is not Episode ep ||
            !e.Users.Any(u => u.Id == p.User)) return;
        if (e is PlaybackStopEventArgs { PlayedToCompletion: true } ||
            Title.Reached(e.PlaybackPositionTicks ?? 0, ep.RunTimeTicks ?? 0, p.Threshold))
            Record(p.User, ep, true);
    }

    private void Saved(object? sender, UserDataSaveEventArgs e)
    {
        if (e.UserId != vault.Current.User || e.Item is not Episode ep) return;
        if (e.SaveReason == UserDataSaveReason.TogglePlayed)
            vault.NoteTick(new(e.UserId, ep.SeasonId, ep.SeriesName ?? "Episode", ep.ParentIndexNumber,
                ep.IndexNumber, ep.IndexNumberEnd, e.UserData.Played, DateTimeOffset.UtcNow));
        if (e.SaveReason == UserDataSaveReason.TogglePlayed ||
            (e.UserData.Played && e.SaveReason is UserDataSaveReason.PlaybackFinished
                or UserDataSaveReason.PlaybackProgress or UserDataSaveReason.UpdateUserData))
            Record(e.UserId, ep, e.UserData.Played);
    }

    private void Record(Guid user, Episode ep, bool watched)
    {
        if (ep.IndexNumber is not int start || start < 1 || user == Guid.Empty) return;
        var end = ep.IndexNumberEnd ?? start;
        bool Needs(Title t) => ep.SeasonId == t.Season && start < t.First + t.Count && end >= t.First &&
            (end != start || t.Seen.Contains(start - t.First + 1) != watched);
        if (!vault.Current.Titles.Any(Needs)) return;
        try
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            vault.Edit(p =>
            {
                if (p.User != user) return null;
                bool changed = false;
                foreach (var t in p.Titles.Where(Needs)) changed |= t.Observe(start, end, watched, today);
                return changed ? p : null;
            });
        }
        catch (Exception ex)
        {
            logger.LogError("Anime Syncarr could not record progress ({Error})", ex.GetType().Name);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!vault.Current.Live) continue;
            foreach (bool mal in new[] { true, false })
            {
                await syncLock.WaitAsync(ct);
                try { await Deliver(mal, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogError("Anime Syncarr storage or worker error ({Error})", ex.GetType().Name);
                }
                finally { syncLock.Release(); }
            }
        }
    }

    internal async Task Deliver(bool mal, CancellationToken ct)
    {
        var p = vault.Current;
        var account = mal ? p.Mal : p.Ani;
        if (!p.Live || account == null) return;
        Delivery State(Title x) => mal ? x.MalSync : x.AniSync;
        var t = p.Titles.FirstOrDefault(x => (mal ? x.Mal : x.Ani) > 0 &&
            State(x).Pending(x) && State(x).Retry <= DateTimeOffset.UtcNow);
        if (t == null) return;

        string? error = null;
        string? receipt = null;
        int score = t.Finished.HasValue && State(t).Score != t.Score ? t.Score : 0;
        try
        {
            if (mal && account.Expires <= DateTimeOffset.UtcNow.AddMinutes(5))
            {
                account = await providers.Refresh(account, ct);
                vault.Edit(x => x with { Mal = account });
            }
            receipt = await providers.Send(mal, account.Token, t, score, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            error = ex switch
            {
                ServiceError se => se.Message,
                HttpRequestException or TaskCanceledException => "Connection failed. Retrying.",
                _ => "Unexpected response. Check the mapping and account."
            };
        }

        vault.Edit(x =>
        {
            var state = State(x.Titles.Single(y => y.Key == t.Key));
            if (error == null)
            {
                state.Reset();
                state.Progress = t.Progress;
                if (score != 0) state.Score = score;
                state.Message = receipt;
            }
            else
            {
                state.Message = error;
                state.Failures = Math.Min(8, state.Failures + 1);
                state.Retry = DateTimeOffset.UtcNow.AddSeconds(60 * Math.Pow(2, state.Failures - 1));
            }
            return x;
        });
    }
}
