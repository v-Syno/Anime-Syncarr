using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Globalization;

namespace AnimeSyncarr;

public sealed class ServiceError(string safeMessage, string? loginError = null) : Exception(safeMessage)
{
    public string? LoginError { get; } = loginError;
}

public sealed class Providers(HttpMessageHandler handler) : IDisposable
{
    private const string MalBase = "https://api.myanimelist.net/v2/";
    public const string Redirect = "http://127.0.0.1:48539/callback";
    private readonly HttpClient _http = new(handler)
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 512 * 1024
    };

    public void Dispose() => _http.Dispose();

    private async Task<JsonNode> Request(HttpMethod method, string url, string? token, HttpContent? content, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(method, url) { Content = content };
        if (token != null) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        message.Headers.UserAgent.ParseAdd("AnimeSyncarr/0.1");
        using var response = await _http.SendAsync(message, ct);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            // Map only known OAuth error identifiers. Provider text may echo credentials.
            string? reason = status switch
            {
                429 => "limited",
                >= 500 => "providerDown",
                _ => null
            };
            if (url == "https://myanimelist.net/v1/oauth2/token" && status is 400 or 401 or 403)
            {
                string? error = null;
                try
                {
                    var jsonError = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject;
                    if (jsonError?["error"] is JsonValue value) value.TryGetValue(out error);
                }
                catch (System.Text.Json.JsonException) { }
                reason = error switch
                {
                    "invalid_client" or "unauthorized_client" => "malClient",
                    "invalid_grant" => "malGrant",
                    _ => status == 401 ? "malClient" : "malRejected"
                };
            }
            if (url == MalBase + "users/@me") reason ??= "malProfile";
            throw new ServiceError(status switch
            {
                401 or 403 => "Access denied. Reconnect the account.",
                429 => "Rate limited. Retrying later.",
                404 => "Entry not found. Check the ID.",
                _ => $"Service returned HTTP {status}."
            }, reason);
        }
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) ?? throw new ServiceError("Empty response.");
        if (json["errors"] != null) throw new ServiceError("AniList rejected the request. Check your token and ID.");
        return json;
    }

    private Task<JsonNode> Graph(string token, string query, object variables, CancellationToken ct) =>
        Request(HttpMethod.Post, "https://graphql.anilist.co", token, JsonContent.Create(new { query, variables }), ct);

    public async Task<Account> AniLogin(string token, CancellationToken ct)
    {
        var result = await Graph(token, "query { Viewer { name } }", new { }, ct);
        return new(result["data"]!["Viewer"]!["name"]!.GetValue<string>(), token);
    }

    public Task<Account> MalLogin(string client, string code, string verifier, CancellationToken ct) =>
        Exchange(client, new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = Redirect
        }, null, ct);

    public Task<Account> Refresh(Account account, CancellationToken ct) =>
        Exchange(account.Client!, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = account.Refresh! }, account.Name, ct);

    private async Task<Account> Exchange(string client, Dictionary<string, string> args, string? name, CancellationToken ct)
    {
        args["client_id"] = client;
        var json = await Request(HttpMethod.Post, "https://myanimelist.net/v1/oauth2/token", null, new FormUrlEncodedContent(args), ct);
        var token = json["access_token"]!.GetValue<string>();
        name ??= (await Request(HttpMethod.Get, MalBase + "users/@me", token, null, ct))["name"]!.GetValue<string>();
        return new(name, token, client, json["refresh_token"]!.GetValue<string>(),
            DateTimeOffset.UtcNow.AddSeconds(json["expires_in"]!.GetValue<int>()));
    }

    private record Remote(int Total, int Progress, bool Complete, bool Dated, string? Name, int? Entry = null);

    public async Task<string> Inspect(bool mal, string token, Title title, CancellationToken ct)
    {
        var remote = await Read(mal, token, title, ct);
        var total = remote.Total == 0 ? "unknown" : remote.Total.ToString(CultureInfo.InvariantCulture);
        var warning = remote.Total > 0 && remote.Total != title.Count ? " (count mismatch)" : "";
        return $"{(mal ? "MAL" : "AniList")} · {remote.Name} · {remote.Progress}/{total}{warning}";
    }

    private async Task<Remote> Read(bool mal, string token, Title t, CancellationToken ct)
    {
        if (mal)
        {
            var result = await Request(HttpMethod.Get, MalBase + $"anime/{t.Mal}?fields=num_episodes,my_list_status%7Bstatus,num_episodes_watched,finish_date%7D", token, null, ct);
            var list = result["my_list_status"];
            return new(result["num_episodes"]!.GetValue<int>(), list?["num_episodes_watched"]?.GetValue<int>() ?? 0,
                list?["status"]?.GetValue<string>() == "completed", !string.IsNullOrEmpty(list?["finish_date"]?.GetValue<string>()), result["title"]?.GetValue<string>());
        }
        var json = await Graph(token, """
            query ($id:Int!) { Media(id:$id,type:ANIME) {
                title { romaji } episodes mediaListEntry { id progress status completedAt { year } }
            } }
            """, new { id = t.Ani }, ct);
        var media = json["data"]?["Media"] ?? throw new ServiceError("AniList title not found.");
        var entry = media["mediaListEntry"];
        return new(media["episodes"]?.GetValue<int>() ?? 0, entry?["progress"]?.GetValue<int>() ?? 0,
            entry?["status"]?.GetValue<string>() == "COMPLETED", entry?["completedAt"]?["year"] != null,
            media["title"]?["romaji"]?.GetValue<string>(), entry?["id"]?.GetValue<int>());
    }

    public async Task<string> Send(bool mal, string token, Title t, int score, CancellationToken ct)
    {
        var old = await Read(mal, token, t, ct);
        if (old.Total > 0 && old.Total != t.Count)
            throw new ServiceError($"Episode count mismatch. Service reports {old.Total}. Check the mapping.");
        var done = t.Finished.HasValue;
        if (done && old.Total == 0)
            throw new ServiceError("Waiting for a confirmed episode count before completion.");
        bool advance = !old.Complete && t.Progress > old.Progress;
        bool finish = done && !old.Complete;
        bool date = done && !old.Dated;
        if (!advance && !finish && !date && score == 0)
            return old.Complete ? "Already completed on service" : $"Already at episode {old.Progress} on service";
        string receipt = done ? "Completion synced" : $"Synced episode {t.Progress}";

        if (mal)
        {
            Dictionary<string, string> fields = [];
            if (advance || finish) fields["status"] = done ? "completed" : "watching";
            if (advance) fields["num_watched_episodes"] = t.Progress.ToString(CultureInfo.InvariantCulture);
            if (date) fields["finish_date"] = t.Finished!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (score > 0) fields["score"] = score.ToString(CultureInfo.InvariantCulture);
            var saved = await Request(HttpMethod.Put, MalBase + $"anime/{t.Mal}/my_list_status", token, new FormUrlEncodedContent(fields), ct);
            if ((advance && saved["num_episodes_watched"]?.GetValue<int>() != t.Progress) ||
                (finish && saved["status"]?.GetValue<string>() != "completed") ||
                (score > 0 && saved["score"]?.GetValue<int>() != score))
                throw new ServiceError("MAL did not confirm the update.");
            if (date && saved["finish_date"]?.GetValue<string>() != fields["finish_date"] &&
                !(await Read(true, token, t, ct)).Dated)
                throw new ServiceError("MAL did not confirm the finish date.");
            return receipt;
        }

        // Omit unchanged arguments entirely so a progress event cannot clear a score or date.
        Dictionary<string, object> values = [];
        List<string> types = [], args = [];
        void Add(string key, string type, object value)
        {
            types.Add("$" + key + ":" + type + "!");
            args.Add(key + ":$" + key);
            values[key] = value;
        }
        if (old.Entry.HasValue) Add("id", "Int", old.Entry.Value);
        else Add("mediaId", "Int", t.Ani);
        if (advance) Add("progress", "Int", t.Progress);
        if (advance || finish) Add("status", "MediaListStatus", done ? "COMPLETED" : "CURRENT");
        if (score > 0) Add("scoreRaw", "Int", score * 10);
        if (date && t.Finished is DateOnly d)
            Add("completedAt", "FuzzyDateInput", new { year = d.Year, month = d.Month, day = d.Day });
        var mutation = $"mutation({string.Join(',', types)}) {{ SaveMediaListEntry({string.Join(',', args)}) {{ id progress status completedAt {{ year }} }} }}";
        var result = await Graph(token, mutation, values, ct);
        var row = result["data"]?["SaveMediaListEntry"];
        if (row?["id"] == null || (advance && row["progress"]?.GetValue<int>() != t.Progress) ||
            (finish && row["status"]?.GetValue<string>() != "COMPLETED") || (date && row["completedAt"]?["year"] == null))
            throw new ServiceError("AniList did not confirm the update.");
        return receipt;
    }
}
