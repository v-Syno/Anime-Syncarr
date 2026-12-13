using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MediaBrowser.Common.Configuration;

namespace AnimeSyncarr;

public record RatingOptions(bool Episodes = true, bool Seasons = true, bool BeforeOutro = false);

public sealed record Profile
{
    public Guid User { get; init; }
    public int Threshold { get; init; } = 85;
    public RatingOptions Prompts { get; init; } = new();
    public bool Live { get; init; }
    public Account? Mal { get; init; }
    public Account? Ani { get; init; }
    public ScanOptions? Scan { get; init; }
    public HashSet<Guid> Excluded { get; init; } = [];
    public List<Title> Titles { get; init; } = [];
}

public record Account(string Name, string Token, string? Client = null, string? Refresh = null, DateTimeOffset? Expires = null);

public sealed record Title(Guid Key, Guid Season, string Name, int First, int Count, int Mal, int Ani)
{
    public HashSet<int> Seen { get; init; } = [];
    public Dictionary<int, int> Ratings { get; init; } = [];
    public int Score { get; set; }
    public DateOnly? Finished { get; set; }
    public Delivery MalSync { get; init; } = new();
    public Delivery AniSync { get; init; } = new();

    // Some providers infer completion from progress alone. Withhold the final
    // number until every episode, including the finale, has been observed.
    public int Progress => Finished.HasValue ? Count : Seen.Where(x => x < Count).DefaultIfEmpty().Max();

    public bool Overlaps(Title other) =>
        (Mal > 0 && Mal == other.Mal) || (Ani > 0 && Ani == other.Ani) ||
        (Season == other.Season && First < other.First + other.Count && other.First < First + Count);

    public bool Observe(int start, int end, bool watched, DateOnly today)
    {
        var changed = false;
        var previous = Progress;
        for (int n = Math.Max(start, First); n <= Math.Min(end, First + Count - 1); n++)
        {
            int relative = n - First + 1;
            changed |= watched ? Seen.Add(relative) : Seen.Remove(relative);
        }
        if (!changed) return false;
        Finished = Seen.Count == Count ? Finished ?? today : null;
        if (previous != Progress)
        {
            MalSync.Wake();
            AniSync.Wake();
        }
        return true;
    }

    public static bool Reached(long position, long runtime, int percent) =>
        runtime > 0 && position >= runtime * (decimal)percent / 100m;

    public bool Rate(int episode, int rating)
    {
        if (rating is < 1 or > 10 || episode < 0 || episode > Count) return false;
        if (episode > 0) Ratings[episode] = rating;
        else
        {
            if (!Finished.HasValue) return false;
            Score = rating;
            MalSync.Wake();
            AniSync.Wake();
        }
        return true;
    }
}

public sealed class Delivery
{
    public int Progress { get; set; }
    public int Score { get; set; }
    public int Failures { get; set; }
    public string? Message { get; set; }
    public DateTimeOffset Retry { get; set; }
    public bool Pending(Title t) => t.Progress > Progress || (t.Finished.HasValue && Score != t.Score);
    public void Wake()
    {
        if (Failures == 0) Retry = default;
    }
    public void Reset()
    {
        Failures = 0;
        Retry = default;
        Message = null;
    }
}

// Copy-on-write. Readers never observe an unfinished update. Credentials are
// excluded from dashboard responses and kept outside plugin configuration XML.
public sealed record ManualTick(Guid User, Guid Season, string Series, int? SeasonNumber,
    int? Episode, int? End, bool Watched, DateTimeOffset At);

public sealed class Vault
{
    // Keep only the most recent manual change for the selected user, in memory.
    private volatile ManualTick? _last;
    public ManualTick? LastTick(Guid user) => _last is { } tick && tick.User == user ? tick : null;

    public void NoteTick(ManualTick tick)
    {
        if (tick.User != Guid.Empty && tick.User == Current.User) _last = tick;
    }
    private readonly object _gate = new();
    private readonly IDataProtector? _protector;
    public bool Unavailable { get; }
    private readonly string _path;
    private volatile Profile _current;
    public Profile Current => _current;

    public Vault(IApplicationPaths paths) : this(Path.Combine(paths.DataPath, "AnimeSyncarr")) { }

    public Vault(string directory)
    {
        _path = Path.Combine(directory, "profile.bin");
        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _protector = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(directory, "keys")))
                .CreateProtector("AnimeSyncarr.profile.v1");
            _current = File.Exists(_path)
                ? JsonSerializer.Deserialize<Profile>(_protector.Unprotect(File.ReadAllBytes(_path))) ?? throw new InvalidDataException()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Security.Cryptography.CryptographicException or JsonException or InvalidDataException)
        {
            // A lost key or damaged profile must not take down Jellyfin or be overwritten.
            Unavailable = true;
            _current = new();
        }
    }

    public bool Edit(Func<Profile, Profile?> change)
    {
        lock (_gate)
        {
            if (Unavailable || _protector == null) throw new InvalidOperationException("Restore the Anime Syncarr profile and keys.");
            var copy = JsonSerializer.Deserialize<Profile>(JsonSerializer.SerializeToUtf8Bytes(_current))!;
            if (change(copy) is not Profile next) return false;
            var bytes = _protector.Protect(JsonSerializer.SerializeToUtf8Bytes(next));
            File.WriteAllBytes(_path + ".tmp", bytes);
            File.Move(_path + ".tmp", _path, true);
            if (_current.User != next.User) _last = null;
            _current = next;
            return true;
        }
    }
}
