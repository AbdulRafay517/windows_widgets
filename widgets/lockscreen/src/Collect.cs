using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LockWidgets;

public record Day(DateOnly Date, int Count, int Level);
public record Heatmap(int Total, int Streak, Day[] Days, bool Stale = false);
// One rate-limit window (e.g. "5h", "Wk", "Fable"); Remaining is percent left.
public record Window(string Label, double Remaining, DateTimeOffset? ResetAt);

public record Quota(string Name, Window[] Windows, bool Stale = false)
{
    public Window? Tightest => Windows.MinBy(w => w.Remaining);
}

public record Snapshot(Heatmap? GitHub, Quota[] Quotas, DateTimeOffset FetchedAt)
{
    public static readonly Snapshot Empty = new(null, [], DateTimeOffset.MinValue);
}

static class Log
{
    static readonly string File = Path.Combine(Store.Dir, "log.jsonl");

    public static void Error(string source, Exception e)
    {
        try
        {
            Directory.CreateDirectory(Store.Dir);
            var root = e.GetBaseException(); // unwrap TargetInvocationException etc.
            System.IO.File.AppendAllText(File, JsonSerializer.Serialize(new
            {
                ts = DateTimeOffset.Now, level = "error", source, error = root.Message, type = root.GetType().FullName, stack = root.StackTrace,
            }) + "\n");
        }
        catch (IOException) { } // logging must never take the widget down
    }
}

static class Store
{
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LockWidgets");
    static readonly string CachePath = Path.Combine(Dir, "cache.v2.json"); // v2: per-window quotas

    public static Snapshot Load()
    {
        try { return JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(CachePath)) ?? Snapshot.Empty; }
        catch (Exception e) when (e is IOException or JsonException) { return Snapshot.Empty; }
    }

    public static void Save(Snapshot s)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(CachePath, JsonSerializer.Serialize(s));
    }
}

static class Collector
{
    public const int Weeks = 17; // fills the small card's grid column at a 12px pitch
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    static readonly string[] Agents = ["Claude", "Codex", "Antigravity"];

    // config.json next to the exe (written by install.ps1): { "wslHome": "\\\\wsl.localhost\\Ubuntu\\home\\me" }
    static readonly string? WslHome = ReadJson(Path.Combine(AppContext.BaseDirectory, "config.json"))?["wslHome"]?.GetValue<string>();

    // Each source fails independently: on error keep the last good value, marked stale.
    public static async Task<Snapshot> Collect(Snapshot prev)
    {
        var gh = Guard("github", GitHub, prev.GitHub is { } h ? h with { Stale = true } : null);
        var quotas = Agents.Select(name => Guard<Quota>(name, name switch
        {
            "Claude" => Claude,
            "Codex" => Codex,
            _ => Antigravity,
        }, (prev.Quotas.FirstOrDefault(q => q.Name == name) ?? new Quota(name, [])) with { Stale = true })).ToArray();
        return new Snapshot(await gh, (await Task.WhenAll(quotas))!, DateTimeOffset.UtcNow);
    }

    // A source that answers 429 is left alone for 10 minutes (its cached value shows dimmed meanwhile),
    // so the 2-minute refresh can't keep a rate limit tripped.
    static readonly ConcurrentDictionary<string, DateTimeOffset> BackoffUntil = new();
    static readonly TimeSpan RateLimitBackoff = TimeSpan.FromMinutes(10);

    static async Task<T?> Guard<T>(string source, Func<Task<T>> live, T? fallback)
    {
        if (BackoffUntil.TryGetValue(source, out var until) && DateTimeOffset.UtcNow < until) return fallback;
        try { return await live(); }
        catch (Exception e)
        {
            if (e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
                BackoffUntil[source] = DateTimeOffset.UtcNow + RateLimitBackoff;
            Log.Error(source, e);
            return fallback;
        }
    }

    static async Task<Heatmap> GitHub()
    {
        var token = Native.ReadCredential("LockWidgets:github") is { } b ? Encoding.Unicode.GetString(b)
            : Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? throw new InvalidOperationException("no GitHub token (run install.ps1 -GitHubToken)");
        var weeks = (await Send(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "https://api.github.com/graphql")
            {
                Content = JsonContent("""{"query":"{ viewer { contributionsCollection { contributionCalendar { weeks { contributionDays { date contributionCount contributionLevel } } } } } }"}"""),
            };
            req.Headers.Authorization = new("Bearer", token);
            return req;
        }))["data"]!["viewer"]!["contributionsCollection"]!["contributionCalendar"]!["weeks"]!.AsArray();
        var days = weeks.TakeLast(Weeks)
            .SelectMany(w => w!["contributionDays"]!.AsArray())
            .Select(d => new Day(DateOnly.Parse((string)d!["date"]!), (int)d["contributionCount"]!, (string)d["contributionLevel"]! switch
            {
                "FIRST_QUARTILE" => 1,
                "SECOND_QUARTILE" => 2,
                "THIRD_QUARTILE" => 3,
                "FOURTH_QUARTILE" => 4,
                _ => 0,
            })).ToArray();
        return new Heatmap(days.Sum(d => d.Count), Streak(days), days);
    }

    // Consecutive active days ending today (today may still be empty without breaking the streak).
    public static int Streak(Day[] days)
    {
        var rest = days.Reverse().SkipWhile((d, i) => i == 0 && d.Count == 0);
        return rest.TakeWhile(d => d.Count > 0).Count();
    }

    static async Task<Quota> Claude()
    {
        var cred = Candidates(@".claude\.credentials.json").Select(ReadJson).OfType<JsonNode>()
            .Select(n => n["claudeAiOauth"]).OfType<JsonNode>()
            .MaxBy(o => (long?)o["expiresAt"] ?? 0) ?? throw new InvalidOperationException("no Claude credentials");
        if ((long)cred["expiresAt"]! < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            throw new InvalidOperationException("Claude token expired; run claude to refresh");
        // `limits` lists every window the plan has: session (5h), weekly_all, weekly_scoped per model (e.g. Fable).
        var limits = (await Send(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
            req.Headers.Authorization = new("Bearer", (string)cred["accessToken"]!);
            req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
            return req;
        }))["limits"]!.AsArray().OfType<JsonNode>();
        return new Quota("Claude", limits.Select(l => new Window(
            (string?)l["kind"] switch
            {
                "session" => "5h",
                "weekly_all" => "Wk",
                var k => (string?)l["scope"]?["model"]?["display_name"] ?? k ?? "?",
            },
            Left((double)(l["percent_precise"] ?? l["percent"])!),
            l["resets_at"] is { } r ? DateTimeOffset.Parse((string)r!) : null)).ToArray());
    }

    static async Task<Quota> Codex()
    {
        // ponytail: freshest auth.json wins (Windows vs WSL); pin one via config if both accounts are live.
        var auth = Candidates(@".codex\auth.json").Select(ReadJson).OfType<JsonNode>()
            .MaxBy(n => (string?)n["last_refresh"] ?? "") ?? throw new InvalidOperationException("no Codex auth.json");
        var rl = (await Send(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
            req.Headers.Authorization = new("Bearer", (string)auth["tokens"]!["access_token"]!);
            req.Headers.Add("ChatGPT-Account-Id", (string)auth["tokens"]!["account_id"]!);
            return req;
        }))["rate_limit"]!;
        return new Quota("Codex", new[] { rl["primary_window"], rl["secondary_window"] }.OfType<JsonNode>()
            .Select(w => new Window(Span((long)w["limit_window_seconds"]!), Left((double)w["used_percent"]!),
                DateTimeOffset.FromUnixTimeSeconds((long)w["reset_at"]!))).ToArray());
    }

    // 18000 -> "5h", 604800 -> "Wk", 2592000 -> "30d"
    public static string Span(long seconds) => TimeSpan.FromSeconds(seconds) switch
    {
        { TotalDays: >= 6 and <= 8 } => "Wk",
        { TotalDays: >= 1 } t => $"{(int)Math.Round(t.TotalDays)}d",
        var t => $"{(int)Math.Round(t.TotalHours)}h",
    };

    static double Left(double usedPercent) => Math.Clamp(100 - usedPercent, 0, 100);

    static (string token, DateTimeOffset expiry)? agyToken;

    // Same source as the agy-usage GNOME extension: consumer quota lives on daily-cloudcode-pa and is only
    // served to User-Agent "antigravity-cli". agy's own access token is used while fresh; otherwise we mint a
    // short-lived one from its refresh token (kept in memory only, agy's credential is never written).
    static async Task<Quota> Antigravity()
    {
        var blob = Native.ReadCredential("gemini:antigravity") ?? throw new InvalidOperationException("agy not signed in");
        var stored = JsonNode.Parse(Encoding.UTF8.GetString(blob))!["token"]!;
        var now = DateTimeOffset.UtcNow;
        if (DateTimeOffset.Parse((string)stored["expiry"]!) > now.AddMinutes(2))
            agyToken = ((string)stored["access_token"]!, DateTimeOffset.Parse((string)stored["expiry"]!));
        else if (agyToken is not { } t || t.expiry < now.AddMinutes(2))
        {
            // install.ps1 extracts agy's public OAuth client from agy.exe into this credential.
            var pairs = Native.ReadCredential("LockWidgets:agy-client") is { } c ? Encoding.Unicode.GetString(c).Split(',')
                : throw new InvalidOperationException("agy token expired and no client stored; rerun install.ps1 or run agy");
            foreach (var client in pairs.Select(p => p.Split('+')).Where(p => p.Length == 2))
            {
                using var res = await Http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = client[0], ["client_secret"] = client[1],
                    ["refresh_token"] = (string)stored["refresh_token"]!, ["grant_type"] = "refresh_token",
                }));
                if (!res.IsSuccessStatusCode) continue;
                var j = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
                agyToken = ((string)j["access_token"]!, now.AddSeconds((int?)j["expires_in"] ?? 3600));
                break;
            }
            if (agyToken is not { } fresh || fresh.expiry < now) throw new InvalidOperationException("agy token refresh failed; run agy");
        }
        Task<JsonNode> Agy(string method) => Send(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "https://daily-cloudcode-pa.googleapis.com/v1internal:" + method) { Content = JsonContent("{}") };
            req.Headers.Authorization = new("Bearer", agyToken!.Value.token);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("antigravity-cli", null));
            return req;
        });
        static DateTimeOffset? Reset(JsonNode b) => b["resetTime"] is { } r ? DateTimeOffset.Parse((string)r!) : null;
        static double Pct(JsonNode b) => Math.Clamp(((double?)b["remainingFraction"] ?? 1) * 100, 0, 100);

        // Groups: Gemini (labelled G5h/GWk) and "Claude and GPT models" (plain 5h/Wk), each with 5h + weekly windows.
        var windows = new List<Window>();
        foreach (var g in (await Agy("retrieveUserQuotaSummary"))["groups"]!.AsArray().OfType<JsonNode>())
        {
            var prefix = Regex.IsMatch((string?)g["displayName"] ?? "", "gemini", RegexOptions.IgnoreCase) ? "G" : "";
            windows.AddRange(g["buckets"]!.AsArray().OfType<JsonNode>().Select(b => new Window(
                prefix + ((string?)b["window"] switch { "5h" => "5h", "weekly" => "Wk", var w => w ?? "?" }), Pct(b), Reset(b))));
        }
        // Like agy-usage: when the summary omits Gemini, derive its 5h window from per-model buckets.
        if (!windows.Any(w => w.Label.StartsWith('G')))
        {
            var gemini = (await Agy("retrieveUserQuota"))["buckets"]!.AsArray().OfType<JsonNode>()
                .Where(b => ((string?)b["modelId"] ?? "").StartsWith("gemini", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (gemini.Length > 0)
                windows.Insert(0, new Window("G5h", gemini.Min(Pct), gemini.Select(Reset).Min()));
        }
        return windows.Count > 0
            ? new Quota("Antigravity", [.. windows.OrderBy(w => !w.Label.StartsWith('G')).ThenBy(w => w.Label.EndsWith("Wk"))]) : throw new InvalidOperationException("no quota buckets");
    }

    // ponytail: touching \\wsl.localhost boots WSL if it is stopped; drop wslHome from config.json to avoid that.
    static IEnumerable<string> Candidates(string rel)
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), rel);
        if (WslHome is not null) yield return Path.Combine(WslHome, rel.Replace('\\', Path.DirectorySeparatorChar));
    }

    static JsonNode? ReadJson(string path)
    {
        try { return JsonNode.Parse(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");

    // On a connection-level failure, a GET is retried through Windows' curl.exe: on this network .NET's TLS
    // handshake to chatgpt.com is reset every time while curl's (also Schannel) gets through.
    static async Task<JsonNode> Send(Func<HttpRequestMessage> make)
    {
        using var req = make();
        if (req.Headers.UserAgent.Count == 0) req.Headers.UserAgent.Add(new ProductInfoHeaderValue("LockWidgets", "1.0"));
        try
        {
            using var res = await Http.SendAsync(req);
            res.EnsureSuccessStatusCode();
            return JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        }
        catch (HttpRequestException e) when (e.StatusCode is null && req.Method == HttpMethod.Get)
        {
            return await Curl(req);
        }
    }

    // Headers (incl. the bearer token) go over stdin, never the command line.
    static async Task<JsonNode> Curl(HttpRequestMessage req)
    {
        var psi = new ProcessStartInfo("curl.exe", ["-sS", "--fail", "--max-time", "15", "-H", "@-", req.RequestUri!.AbsoluteUri])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        await p.StandardInput.WriteAsync(req.Headers.ToString());
        p.StandardInput.Close();
        var body = p.StandardOutput.ReadToEndAsync();
        var err = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new HttpRequestException($"curl exit {p.ExitCode}: {(await err).Trim()}");
        return JsonNode.Parse(await body)!;
    }
}
