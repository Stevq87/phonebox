using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record SlackMention(string Id, string Channel, string User, string Text, string? Permalink, long Ts);
public sealed record SlackTodo(string Id, string Text, long? DueAt, bool Complete);
public sealed record SlackSnapshot(bool Configured, string? Team, IReadOnlyList<SlackMention> Mentions,
    IReadOnlyList<SlackTodo> Todos, int UnreadCount, string? Error, long? UpdatedAt);

/// <summary>
/// Polls Slack (api.slack.com) for unread mentions and reminders when a Slack widget is on an enabled page
/// and a user token is set. The token never goes to the phone.
/// </summary>
public sealed class SlackMonitor : BackgroundService
{
    private readonly ConfigStore _config;
    private readonly ILogger<SlackMonitor> _log;
    private readonly HttpClient _http;
    private volatile SlackSnapshot _snap = new(false, null, [], [], 0, null, null);

    public SlackMonitor(ConfigStore config, ILogger<SlackMonitor> log)
        : this(config, log, new HttpClient(new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(20) }) { }

    internal SlackMonitor(ConfigStore config, ILogger<SlackMonitor> log, HttpClient http)
    {
        _config = config;
        _log = log;
        _http = http;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox/" + AppPaths.Version);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public SlackSnapshot Snapshot() => _snap;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var delay = 15_000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _snap = await RefreshAsync(ct);
                delay = string.IsNullOrEmpty(_snap.Error) ? 45_000 : 90_000;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogDebug("slack: {Msg}", ex.Message);
                var prev = _snap;
                _snap = prev with { Error = "Could not reach Slack" };
                delay = 90_000;
            }
            await Wake.Delay(TimeSpan.FromMilliseconds(delay), ct);
        }
    }

    internal async Task<SlackSnapshot> RefreshAsync(CancellationToken ct)
    {
        var cfg = _config.Get();
        var token = cfg.Slack.Token;
        if (string.IsNullOrWhiteSpace(token))
            return new SlackSnapshot(false, null, [], [], 0, null, null);
        if (!Wanted(cfg))
            return new SlackSnapshot(true, _snap.Team, _snap.Mentions, _snap.Todos, _snap.UnreadCount, null, _snap.UpdatedAt);

        var auth = await Call("auth.test", token, null, ct);
        if (!Ok(auth, out var authErr))
            return Fail(authErr == "invalid_auth" ? "Invalid Slack token" : (authErr ?? "Slack auth failed"));

        var team = Str(auth, "team") ?? Str(auth, "user");
        var user = Str(auth, "user");
        var query = string.IsNullOrEmpty(user) ? "to:me" : "@" + user;
        var search = await Call("search.messages", token, new() { ["query"] = query, ["count"] = "20", ["sort"] = "timestamp" }, ct);
        IReadOnlyList<SlackMention> mentions = [];
        string? searchErr = null;
        if (Ok(search, out searchErr)) mentions = ParseMentions(search);
        else if (searchErr is "missing_scope" or "not_allowed_token_type")
            searchErr = "Token needs search:read (user token from api.slack.com)";

        var reminders = await Call("reminders.list", token, null, ct);
        IReadOnlyList<SlackTodo> todos = [];
        string? remErr = null;
        if (Ok(reminders, out remErr)) todos = ParseTodos(reminders);
        else if (remErr is "missing_scope" or "not_allowed_token_type")
            remErr = "Token needs reminders:read (user token from api.slack.com)";

        var err = searchErr is not null && mentions.Count == 0 ? searchErr
            : remErr is not null && todos.Count == 0 ? remErr
            : null;
        return new SlackSnapshot(true, team, mentions, todos, mentions.Count,
            err, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public async Task<string?> CompleteReminderAsync(string id, CancellationToken ct)
    {
        if (!IsSafeId(id)) return "Invalid reminder";
        var cfg = _config.Get();
        var token = cfg.Slack.Token;
        if (string.IsNullOrWhiteSpace(token)) return "Slack is not configured";
        if (!Wanted(cfg)) return "Add a Slack to-do widget to an enabled page";
        var doc = await Call("reminders.complete", token, new() { ["reminder"] = id }, ct, HttpMethod.Post);
        if (!Ok(doc, out var err)) return err == "missing_scope" ? "Token needs reminders:write to complete to-dos" : (err ?? "Could not complete");
        _snap = _snap with { Todos = _snap.Todos.Where(t => t.Id != id).ToList() };
        return null;
    }

    internal static IReadOnlyList<SlackMention> ParseMentions(JsonElement root)
    {
        if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Object) return [];
        if (!messages.TryGetProperty("matches", out var matches) || matches.ValueKind != JsonValueKind.Array) return [];
        var list = new List<SlackMention>();
        foreach (var m in matches.EnumerateArray())
        {
            var id = Str(m, "iid") ?? Str(m, "ts") ?? "";
            if (id == "") continue;
            var channel = "";
            if (m.TryGetProperty("channel", out var ch) && ch.ValueKind == JsonValueKind.Object)
                channel = Str(ch, "name") ?? Str(ch, "id") ?? "";
            var text = Truncate(Str(m, "text") ?? "", 160);
            var user = Str(m, "username") ?? Str(m, "user") ?? "";
            var permalink = Str(m, "permalink");
            var ts = ParseTs(Str(m, "ts"));
            list.Add(new SlackMention(id, channel, user, text, permalink, ts));
            if (list.Count >= 20) break;
        }
        return list;
    }

    internal static IReadOnlyList<SlackTodo> ParseTodos(JsonElement root)
    {
        if (!root.TryGetProperty("reminders", out var reminders) || reminders.ValueKind != JsonValueKind.Array) return [];
        var list = new List<SlackTodo>();
        foreach (var r in reminders.EnumerateArray())
        {
            var id = Str(r, "id") ?? "";
            if (id == "") continue;
            var complete = (r.TryGetProperty("complete_ts", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out var cts) && cts > 0)
                || (r.TryGetProperty("completed", out var done) && done.ValueKind == JsonValueKind.True);
            if (complete) continue;
            long? due = r.TryGetProperty("time", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var sec) && sec > 0
                ? sec * 1000 : null;
            list.Add(new SlackTodo(id, Truncate(Str(r, "text") ?? "", 160), due, false));
            if (list.Count >= 30) break;
        }
        return list;
    }

    internal static bool IsSafeId(string id) =>
        id.Length is >= 2 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool Wanted(AgentConfig cfg) =>
        cfg.Widgets(enabledPagesOnly: true).Any(w => w.Type is "slack-mentions" or "slack-todos");

    private SlackSnapshot Fail(string error)
    {
        var prev = _snap;
        return new SlackSnapshot(true, prev.Team, prev.Mentions, prev.Todos, prev.UnreadCount, error,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private async Task<JsonElement> Call(string method, string token, Dictionary<string, string>? args, CancellationToken ct,
        HttpMethod? httpMethod = null)
    {
        var url = "https://slack.com/api/" + method;
        if (args is { Count: > 0 } && httpMethod is null)
            url += "?" + string.Join("&", args.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
        using var req = new HttpRequestMessage(httpMethod ?? HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (httpMethod == HttpMethod.Post && args is { Count: > 0 })
            req.Content = new FormUrlEncodedContent(args);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (res.StatusCode == HttpStatusCode.TooManyRequests)
        {
            using var rate = JsonDocument.Parse("""{"ok":false,"error":"ratelimited"}""");
            return rate.RootElement.Clone();
        }
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        return doc.RootElement.Clone();
    }

    private static bool Ok(JsonElement root, out string? error)
    {
        error = null;
        if (root.ValueKind != JsonValueKind.Object) { error = "bad_response"; return false; }
        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return true;
        error = Str(root, "error") ?? "unknown_error";
        return false;
    }

    private static string? Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long ParseTs(string? s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        var dot = s.IndexOf('.');
        var sec = dot < 0 ? s : s[..dot];
        return long.TryParse(sec, out var n) ? n * 1000 : 0;
    }

    private static string Truncate(string s, int max)
    {
        s = s.Replace("\n", " ").Replace("\r", " ").Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
