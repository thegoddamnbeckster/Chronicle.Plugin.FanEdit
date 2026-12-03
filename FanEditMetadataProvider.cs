using PluginAuthException = Chronicle.Plugins.PluginAuthException;
using Chronicle.Plugin.FanEdit.Models;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using System.Net;
using System.Text.Json;
using Serilog;

namespace Chronicle.Plugin.FanEdit;

/// <summary>
/// IMetadataProvider implementation for fanedit.org (IFDB).
/// Supports media type "fanedits" only.
/// </summary>
public sealed class FanEditMetadataProvider : IMetadataProvider, IDisposable
{
    private const string BaseUrl        = "https://fanedit.org";
    private const string SearchBase    = "https://fanedit.org/fanedit-search/tag/originalmovietitle";
    private const int    ScoreThreshold = 25;

    private static readonly ILogger _log = Log.ForContext<FanEditMetadataProvider>();

    // Cap on how long we'll wait before the single retry, regardless of what a 429/503
    // response asks for — matches the bounded-backoff convention used across the other
    // metadata plugins (TMDB, TheTVDB) rather than trusting an arbitrarily large value.
    private static readonly TimeSpan MaxBackoffWait = TimeSpan.FromSeconds(30);

    private string?             _username;
    private string?             _password;
    private FanEditRateLimiter? _limiter;
    private FanEditAuthService? _auth;
    private FanEditScraper?     _scraper;
    private HttpClient?         _http;
    private HttpClient?         _imageHttp;

    // Browser sign-in (off unless the owner switches it on). When on, pages come from the helper and _auth is not used.
    private bool                _browserMode;
    private string?             _helperDll;
    private string              _browserFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Chronicle.FanEdit.Browser");
    private string SignedInMarker => Path.Combine(_browserFolder, "signed-in");

    // ── Identity ──────────────────────────────────────────────────────────
    public string PluginId => "chronicle.plugin.fanedit";
    public string Name     => "FanEdit";
    public string Version  => System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(FanEditMetadataProvider).Assembly)?.InformationalVersion.Split('+')[0] ?? "1.0.2";
    public string Author   => "Chronicle Contributors";

    // ── Capabilities ──────────────────────────────────────────────────────
    public MediaTypeSupport[] GetSupportedMediaTypes() =>
    [
        new MediaTypeSupport
        {
            MediaTypeName   = "fanedits",
            DisplayName     = "Fan Edits",
            HierarchyLevels = 1,
            DefaultPriority = 10,
            SupportedFields = ["title", "overview", "year", "poster_url", "backdrop_url",
                               "runtime_minutes", "genres", "cast", "crew", "rating", "tags"],
        },
    ];

    public PluginSettingsSchema GetSettingsSchema() => new()
    {
        Settings =
        [
            new SettingDefinition
            {
                Key      = "username",
                Label    = "fanedit.org Username",
                Description = "Your fanedit.org account name. Chronicle signs in as you to read the fan edit database. Create a free account at https://fanedit.org first if you do not have one.",
                Type     = SettingType.Text,
                Required = true,
            },
            new SettingDefinition
            {
                Key      = "password",
                Label    = "fanedit.org Password",
                Description = "The password for that account. Stored hidden and used only to sign in to fanedit.org; it is never shown again after you save.",
                Type     = SettingType.Password,
                Required = true,
            },
            new SettingDefinition
            {
                Key          = "browser_sign_in",
                Label        = "Sign in through a browser window",
                Description  = "For when fanedit.org asks for a human check. A browser window opens on the computer running Chronicle with your " +
                               "login filled in; you pass the check and press Log In, and the window hides while Chronicle reads. It comes back " +
                               "only if the site asks again. Works only when Chronicle runs in your Windows desktop session, and only for " +
                               "work you start yourself (a FanEdit task, or Refresh on an item). Check that the site's terms allow your use.",
                Type         = SettingType.Boolean,
                Required     = false,
                DefaultValue = "false",
            },
            new SettingDefinition
            {
                Key          = "request_delay_ms",
                Label        = "Request Delay (ms)",
                Description  = "Minimum delay between requests. Floor: 1000 ms. Be kind to the server.",
                Type         = SettingType.Number,
                Required     = false,
                DefaultValue = "1000",
            },
            new SettingDefinition
            {
                Key          = "user_agent",
                Label        = "User-Agent String",
                Description  = "Identifies Chronicle to the server. Root-caused live (2026-09-28): " +
                                "this used to default to a real Chrome browser string, which " +
                                "identifies this traffic as a browser instead of what it actually is.",
                Type         = SettingType.Text,
                Required     = false,
                DefaultValue = "Chronicle/1.0 (+https://github.com/thegoddamnbeckster/Chronicle)",
            },
        ]
    };

    // ── Test seam ─────────────────────────────────────────────────────────
    /// <summary>
    /// Injects a stub HttpClient/limiter directly, bypassing Configure()'s real
    /// HttpClientHandler + cookie-jar construction so tests can exercise HTTP-facing
    /// methods (e.g. GetImageAsync, which only needs _http and _limiter) against a fake
    /// handler. Internal via InternalsVisibleTo("Chronicle.Plugin.FanEdit.Tests").
    /// </summary>
    internal void ConfigureForTesting(HttpClient http, FanEditRateLimiter limiter)
    {
        _http    = http;
        _limiter = limiter;
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────
    /// <summary>Called by the host when the plugin is taken out: ends a running browser helper, which holds files in the plugin's folder.</summary>
    public void Dispose()
    {
        _http?.Dispose();
        _imageHttp?.Dispose();
    }

    public void Configure(IReadOnlyDictionary<string, string> settings)
    {
        _username = settings.GetValueOrDefault("username");
        _password = settings.GetValueOrDefault("password");

        var delayMs = settings.TryGetValue("request_delay_ms", out var d) && int.TryParse(d, out var di) ? di : 1000;
        var ua      = settings.GetValueOrDefault("user_agent",
            "Chronicle/1.0 (+https://github.com/thegoddamnbeckster/Chronicle)");

        _limiter = new FanEditRateLimiter(delayMs);
        _scraper = new FanEditScraper();

        _http?.Dispose();                       // ends a browser helper still running under the old settings
        _imageHttp?.Dispose();
        _imageHttp = null;
        _auth      = null;
        _browserMode = settings.TryGetValue("browser_sign_in", out var b) && bool.TryParse(b, out var on) && on;
        if (_browserMode)
        {
            _helperDll = settings.TryGetValue(IPluginTask.DataDirectorySettingsKey, out var data) && Path.GetDirectoryName(data) is { } folder
                ? Path.Combine(folder, "browser", "Chronicle.Plugin.FanEdit.Browser.dll")
                : null;
            var helper  = _helperDll;
            var profile = Path.Combine(_browserFolder, "profile");
            var session = new FanEditBrowserSession(
                () => FanEditBrowserSession.StartHelper(helper ?? "", profile),
                _username ?? "", _password ?? "", MarkSignedIn);
            // A person may be at the window for minutes, so this client sets no deadline of its own: the host's call deadline and the
            // session's own silence limits end a stuck call.
            _http      = new HttpClient(new FanEditBrowserHandler(session)) { Timeout = Timeout.InfiniteTimeSpan };
            _imageHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _imageHttp.DefaultRequestHeaders.Add("User-Agent", ua);
            return;
        }

        var cookies = new CookieContainer();
        var handler = new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = true };
        _http       = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Add("User-Agent", ua);
        _auth = new FanEditAuthService(_http, cookies, _limiter);
    }

    // ── Core operations ───────────────────────────────────────────────────
    private static readonly System.Text.RegularExpressions.Regex _trailingYear =
        new(@"\s*\(\d{4}\)\s*$");
    private static readonly System.Text.RegularExpressions.Regex _slugNoise =
        new(@"[^a-z0-9\s-]");
    // Primary separator patterns — anything to the right of these is "edit name", not movie title.
    private static readonly System.Text.RegularExpressions.Regex _editSeparator =
        new(@"\s+[-–—:]\s+|\s*:\s*");

    // IFDB often uses full canonical episode titles rather than short franchise names.
    // This map expands short slugs we'd generate naturally to the IFDB canonical forms.
    private static readonly Dictionary<string, string[]> _slugExpansions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["star-wars"]                  = ["star-wars-episode-iv-a-new-hope", "star-wars-a-new-hope"],
            ["the-empire-strikes-back"]    = ["star-wars-episode-v-the-empire-strikes-back"],
            ["empire-strikes-back"]        = ["star-wars-episode-v-the-empire-strikes-back"],
            ["return-of-the-jedi"]         = ["star-wars-episode-vi-return-of-the-jedi"],
            ["the-phantom-menace"]         = ["star-wars-episode-i-the-phantom-menace"],
            ["attack-of-the-clones"]       = ["star-wars-episode-ii-attack-of-the-clones"],
            ["revenge-of-the-sith"]        = ["star-wars-episode-iii-revenge-of-the-sith"],
            ["the-force-awakens"]          = ["star-wars-the-force-awakens", "star-wars-episode-vii-the-force-awakens"],
            ["the-last-jedi"]              = ["star-wars-the-last-jedi", "star-wars-episode-viii-the-last-jedi"],
            ["the-rise-of-skywalker"]      = ["star-wars-the-rise-of-skywalker", "star-wars-episode-ix-the-rise-of-skywalker"],
        };

    /// <summary>
    /// Generates JReviews originalmovietitle slug candidates from a raw title.
    /// "Alien - Darksteel Cut (2023)" → ["alien", "alien-darksteel-cut", "alien-darksteel"]
    /// </summary>
    private static List<string> BuildSlugCandidates(string rawTitle)
    {
        var clean = _trailingYear.Replace(rawTitle, "").Trim();
        var candidates = new List<string>();

        // First candidate: part before the first edit separator (likely the original movie title).
        // Also add the article-toggled variant because IFDB tags vary — some use "the-empire-strikes-back",
        // others use "empire-strikes-back", and we can't know which without fetching.
        var separatorMatch = _editSeparator.Match(clean);
        if (separatorMatch.Success && separatorMatch.Index > 0)
        {
            var prefix = clean[..separatorMatch.Index].Trim();
            var prefixSlug = ToSlug(prefix);
            candidates.Add(prefixSlug);
            candidates.Add(ToggleLeadingArticle(prefixSlug));

            // Inject canonical IFDB episode titles for known franchise short slugs.
            foreach (var slug in new[] { prefixSlug, ToggleLeadingArticle(prefixSlug) })
            {
                if (_slugExpansions.TryGetValue(slug, out var expansions))
                    foreach (var exp in expansions)
                        if (!candidates.Contains(exp, StringComparer.OrdinalIgnoreCase))
                            candidates.Add(exp);
            }
        }

        // Full cleaned title as a slug — covers edits that don't use a separator.
        var fullSlug = ToSlug(clean);
        if (!candidates.Contains(fullSlug, StringComparer.OrdinalIgnoreCase))
            candidates.Add(fullSlug);

        // Progressively shorter word groups from the full title.
        var words = fullSlug.Split('-', StringSplitOptions.RemoveEmptyEntries);
        for (var take = words.Length - 1; take >= 1; take--)
        {
            var shorter = string.Join("-", words[..take]);
            if (!candidates.Contains(shorter, StringComparer.OrdinalIgnoreCase))
                candidates.Add(shorter);
        }

        // After truncation, inject canonical expansions for any franchise short slugs that landed
        // in the list (covers titles with no separator like "The Empire Strikes Back Revisited").
        var expansionsToAdd = new List<string>();
        foreach (var c in candidates.ToList())
            if (_slugExpansions.TryGetValue(c, out var exps))
                foreach (var exp in exps)
                    if (!candidates.Contains(exp, StringComparer.OrdinalIgnoreCase) &&
                        !expansionsToAdd.Contains(exp, StringComparer.OrdinalIgnoreCase))
                        expansionsToAdd.Add(exp);
        candidates.AddRange(expansionsToAdd);

        return candidates;
    }

    /// <summary>
    /// Returns the slug with its leading article toggled.
    /// "the-empire-strikes-back" → "empire-strikes-back"
    /// "empire-strikes-back"     → "the-empire-strikes-back"
    /// </summary>
    private static string ToggleLeadingArticle(string slug)
    {
        foreach (var article in new[] { "the-", "a-", "an-" })
        {
            if (slug.StartsWith(article, StringComparison.Ordinal))
                return slug[article.Length..];
        }
        return "the-" + slug;
    }

    private static string ToSlug(string text)
    {
        text = text.ToLowerInvariant();
        text = _slugNoise.Replace(text, " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", "-").Trim('-');
        return text;
    }

    // ── Rate-limit handling ───────────────────────────────────────────────────

    /// <summary>
    /// fanedit.org has no published rate limit or documented API at all -- this is an
    /// unofficial scrape of a WordPress/JReviews site, throttled client-side via
    /// <see cref="FanEditRateLimiter"/>. The README has always promised a 429/503 backoff
    /// (README.md: "Back off request_delay_ms * 3, retry once") that the code never actually
    /// implemented -- a rate-limited or overloaded response fell straight through to
    /// EnsureSuccessStatusCode() and threw. This delivers that promised behavior: a single
    /// bounded retry, honoring Retry-After when the server sends one, otherwise falling back
    /// to the documented request_delay_ms * 3 formula.
    /// </summary>
    private async Task<HttpResponseMessage> GetWithRateLimitAsync(string url, CancellationToken ct, HttpClient? client = null)
    {
        client ??= _http!;
        var resp = await client.GetAsync(url, ct);

        if (resp.StatusCode != HttpStatusCode.TooManyRequests &&
            resp.StatusCode != HttpStatusCode.ServiceUnavailable)
            return resp;

        var fallback = TimeSpan.FromMilliseconds(_limiter!.DelayMs * 3);
        var wait     = resp.Headers.RetryAfter?.Delta ?? fallback;
        if (wait > MaxBackoffWait) wait = MaxBackoffWait;

        _log.Warning(
            "FanEdit: rate-limited ({Status}); waiting {Seconds}s before one retry",
            (int)resp.StatusCode, wait.TotalSeconds);

        var asked = resp.Headers.RetryAfter?.Delta ?? wait;
        resp.Dispose();
        await Task.Delay(wait, ct);
        var again = await client.GetAsync(url, ct);
        if (again.StatusCode != HttpStatusCode.TooManyRequests && again.StatusCode != HttpStatusCode.ServiceUnavailable)
            return again;

        // Still limited or overloaded: say so (a pause, not "nothing found"), with what the site asked for, so the queue holds the item.
        again.Dispose();
        throw new HttpRequestException("fanedit.org is rate limiting or overloaded", null, HttpStatusCode.TooManyRequests)
            { Data = { ["RetryAfter"] = asked } };
    }

    public async Task<IReadOnlyList<ScoredCandidate>> SearchAsync(
        MediaSearchContext context, CancellationToken ct = default)
    {
        EnsureConfigured();
        await EnsureSessionAsync(ct);

        var rawTitles = new List<string> { context.Name };
        if (context.AltTitles is { Count: > 0 })
            rawTitles.AddRange(context.AltTitles);

        // Expand each raw title into JReviews originalmovietitle slug candidates.
        var slugsToTry = rawTitles
            .SelectMany(BuildSlugCandidates)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var seen       = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<ScoredCandidate>();

        foreach (var slug in slugsToTry)
        {
            if (candidates.Count >= 5) break; // enough results, stop searching

            await _limiter!.ThrottleAsync(ct);
            var url  = $"{SearchBase}/{slug}/?criteria=2";
            var resp = await GetWithRateLimitAsync(url, ct);
            if (!resp.IsSuccessStatusCode) continue;

            // Session may expire server-side mid-batch; a redirect to wp-login.php
            // returns 200 but contains no fan-edit listings.
            if (FanEditAuthService.IsSessionExpiredResponse(resp))
            {
                await _auth!.EnsureSessionAsync(_username!, _password!, ct);
                await _limiter.ThrottleAsync(ct);
                resp = await GetWithRateLimitAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;
            }

            var html         = await resp.Content.ReadAsStringAsync(ct);
            var canonicalUrl = FanEditScraper.GetCanonicalUrl(html);

            // JReviews redirects directly to the fan-edit detail page when a tag has
            // exactly one match (HttpClient follows the redirect transparently, so
            // resp.RequestMessage.RequestUri is still the original URL — use the
            // canonical <link> in the HTML to detect where we actually landed).
            // Check BEFORE ParseSearchResults because Strategy 2 (permalink links)
            // returns noisy sidebar/nav results from the detail page that block this path.
            // A redirect to a detail page means the canonical URL looks like a root-level
            // fanedit.org post permalink (e.g. /waterworld-the-ulysses-cut/) — NOT a
            // search/tag/category URL (e.g. /fanedit-search/tag/...). Use the same
            // _postSlugPattern from FanEditScraper to distinguish the two.
            bool redirectedToDetail =
                !string.IsNullOrWhiteSpace(canonicalUrl) &&
                !FanEditAuthService.IsSessionExpiredResponse(resp) &&
                FanEditScraper.IsDetailPageUrl(canonicalUrl!);

            List<FanEditSearchResult> results;
            if (redirectedToDetail)
            {
                try
                {
                    var entry = _scraper!.ParseDetailPage(html, canonicalUrl!);
                    results = [new FanEditSearchResult
                    {
                        Title        = entry.Title ?? string.Empty,
                        Year         = entry.Year,
                        ThumbnailUrl = entry.PosterUrl,
                        Url          = canonicalUrl!,
                    }];
                }
                catch { results = []; }
            }
            else
            {
                results = _scraper!.ParseSearchResults(html);
            }

            if (results.Count == 0) continue;

            foreach (var r in results)
            {
                if (!seen.Add(r.Url)) continue;
                var score = ScoreSearchResult(context, r);
                if (score >= ScoreThreshold)
                    candidates.Add(new ScoredCandidate(
                        Metadata: new MediaMetadata
                        {
                            Title      = r.Title,
                            Year       = r.Year,
                            PosterUrl  = r.ThumbnailUrl,
                            ExternalId = UrlToExternalId(r.Url),
                        },
                        Score: score
                    ));
            }

            // Stop early only on a high-confidence match; a single marginal hit should not
            // prevent more-specific slug candidates (e.g. "the-empire-strikes-back") from running.
            if (candidates.Any(c => c.Score >= 60) || candidates.Count >= 3) break;
        }

        return candidates.OrderByDescending(c => c.Score).Take(10).ToList();
    }

    public async Task<MediaMetadata> GetByIdAsync(string externalId, CancellationToken ct = default)
    {
        EnsureConfigured();
        await EnsureSessionAsync(ct);

        var url = ResolveUrl(externalId);
        await _limiter!.ThrottleAsync(ct);
        var resp = await GetWithRateLimitAsync(url, ct);

        if (FanEditAuthService.IsSessionExpiredResponse(resp))
        {
            // Re-authenticate once and retry — throw PluginAuthException if login fails
            var ok = await _auth!.EnsureSessionAsync(_username!, _password!, ct);
            if (!ok)
                throw LoginFailure("Session expired and re-login failed. Check your username and password in plugin settings.");
            await _limiter.ThrottleAsync(ct);
            resp = await GetWithRateLimitAsync(url, ct);
        }

        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new KeyNotFoundException($"No IFDB entry found at {url}");

        resp.EnsureSuccessStatusCode();
        var html  = await resp.Content.ReadAsStringAsync(ct);
        var entry = _scraper!.ParseDetailPage(html, url);

        return MapToMetadata(entry, url);
    }

    public async Task<byte[]> GetImageAsync(string url, CancellationToken ct = default)
    {
        EnsureConfigured();
        // The session cookie rides on this client, so it is only ever sent to FanEdit's own hosts.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !(uri.Host.Equals("fanedit.org", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".fanedit.org", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("This plugin fetches images only from fanedit.org.");
        await _limiter!.ThrottleAsync(ct);
        var resp = await GetWithRateLimitAsync(url, ct, _imageHttp ?? _http);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<bool> HealthCheckAsync(CancellationToken ct = default)
    {
        if (_browserMode)
        {
            // Never opens a window: it reports whether one could be used, and whether sign-in has ever succeeded here.
            if (FanEditBrowserSession.WhyUnavailable(_helperDll) is { } why) throw new InvalidOperationException(why);
            if (!File.Exists(SignedInMarker))
                throw new InvalidOperationException("Not signed in yet. Run a FanEdit task or Refresh a fan edit, then complete the check in the window.");
            return true;
        }
        if (_auth is null || _username is null || _password is null) return false;
        try { return await _auth.EnsureSessionAsync(_username, _password, ct); }
        catch { return false; }
    }

    // ── Private helpers ───────────────────────────────────────────────────

    private void EnsureConfigured()
    {
        if (_limiter is null)
            throw new InvalidOperationException(
                "FanEditMetadataProvider is not configured. Call Configure() first.");
    }

    /// <summary>The error for a failed login: when fanedit.org is showing its human-verification check the message says so (a wrong
    /// password is not the problem), otherwise the usual credentials message.</summary>
    private PluginAuthException LoginFailure(string credentialsMessage) => new(
        "chronicle.plugin.fanedit",
        _auth!.HumanCheckActive
            ? "fanedit.org is showing a human-verification check (Cloudflare), so Chronicle cannot sign in right now. Your username and " +
              "password are not the problem. Open fanedit.org in your browser and complete the check; Chronicle sends no further requests " +
              "for an hour and then tries once more."
            : credentialsMessage);

    private void MarkSignedIn()
    {
        try
        {
            Directory.CreateDirectory(_browserFolder);
            File.WriteAllText(SignedInMarker, DateTime.UtcNow.ToString("O"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Debug(ex, "FanEdit: could not note the successful sign-in");
        }
    }

    private async Task EnsureSessionAsync(CancellationToken ct)
    {
        if (_browserMode) return;               // the browser helper signs in when it loads a page
        if (!_auth!.IsSessionEstablished)
        {
            var ok = await _auth.EnsureSessionAsync(_username!, _password!, ct);
            if (!ok)
                throw LoginFailure("Could not log in to fanedit.org. Check your username and password in plugin settings.");
        }
    }

    private static int ScoreSearchResult(MediaSearchContext ctx, FanEditSearchResult r)
    {
        var score = 0;

        // Normalise both sides: strip punctuation, lowercase, collapse spaces.
        var norm  = NormaliseForScore(r.Title);
        var query = NormaliseForScore(_trailingYear.Replace(ctx.Name, ""));

        if (norm == query)
            score += 60;
        else if (norm.Length > 0 && query.Length > 0 && (norm.Contains(query) || query.Contains(norm)))
            score += 40;
        else if (LevenshteinRatio(norm, query) <= 0.3)
            score += 30;
        else
        {
            // Partial word overlap: count shared words
            var queryWords  = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var normWords   = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            var shared      = queryWords.Count(w => normWords.Contains(w));
            if (shared > 0)
                score += Math.Min(30, shared * 10);
        }

        if (ctx.Year.HasValue && r.Year.HasValue)
        {
            var diff = Math.Abs(ctx.Year.Value - r.Year.Value);
            if (diff == 0)      score += 20;
            else if (diff == 1) score += 10;
            else                score -= 10;
        }

        return score;
    }

    private static string NormaliseForScore(string s)
    {
        s = _trailingYear.Replace(s, "");
        // Colon and hyphen are used interchangeably as an edit-name separator between sources
        // ("Alien - Darksteel Cut" here vs "Alien: Darksteel Cut" on fanedit.org) -- treat both
        // as whitespace so this doesn't fall through to the much weaker Levenshtein/word-overlap
        // fallbacks below over what is otherwise an exact title match. _slugNoise alone doesn't
        // do this: it deliberately keeps hyphens (see BuildSlugCandidates, which needs them for
        // URL slugs), so it can't be reused here as-is.
        s = s.ToLowerInvariant().Replace(":", " ").Replace("-", " ");
        s = _slugNoise.Replace(s, " ");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ");
        return s.Trim();
    }

    private static double LevenshteinRatio(string a, string b)
    {
        if (a == b) return 0;
        var maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0) return 0;
        return (double)LevenshteinDistance(a, b) / maxLen;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        for (var j = 1; j <= b.Length; j++)
        {
            var cost = a[i - 1] == b[j - 1] ? 0 : 1;
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
        }
        return d[a.Length, b.Length];
    }

    private static string UrlToExternalId(string url)
    {
        // https://www.fanedit.org/blade-runner-the-final-edit/ → fanedit:blade-runner-the-final-edit
        var slug = url.TrimEnd('/').Split('/').LastOrDefault() ?? url;
        return $"fanedit:{slug}";
    }

    private static string ResolveUrl(string externalId)
    {
        if (externalId.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            // Validate host before using the URL — prevent SSRF by ensuring only
            // fanedit.org URLs are fetched. Any other host is rejected outright.
            if (!Uri.TryCreate(externalId, UriKind.Absolute, out var uri) ||
                (!uri.Host.Equals("www.fanedit.org", StringComparison.OrdinalIgnoreCase) &&
                 !uri.Host.Equals("fanedit.org",     StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException(
                    $"URL must be a fanedit.org address: '{externalId}'");
            return externalId;
        }
        if (externalId.StartsWith("fanedit:", StringComparison.OrdinalIgnoreCase))
        {
            var id = externalId["fanedit:".Length..];
            return int.TryParse(id, out _)
                ? $"{BaseUrl}/ifdb/{id}/"
                : $"{BaseUrl}/{id}/";
        }
        return int.TryParse(externalId, out _)
            ? $"{BaseUrl}/ifdb/{externalId}/"
            : $"{BaseUrl}/{externalId}/";
    }

    private static MediaMetadata MapToMetadata(FanEditEntry entry, string url)
    {
        var extData = new Dictionary<string, object?>
        {
            ["originalTitle"]     = entry.OriginalTitle,
            ["originalYear"]      = entry.OriginalYear,
            ["originalImdbId"]    = entry.OriginalImdbId,
            ["editorUsername"]    = entry.EditorUsername,
            ["editorProfileUrl"]  = entry.EditorProfileUrl,
            ["fanEditType"]       = entry.FanEditType,
            ["ifdbCategories"]    = entry.IfdbCategories,
            ["techSpecs"]         = entry.TechSpecs is null ? null : new
            {
                videoCodec      = entry.TechSpecs.VideoCodec,
                audioCodec      = entry.TechSpecs.AudioCodec,
                resolution      = entry.TechSpecs.Resolution,
                aspectRatio     = entry.TechSpecs.AspectRatio,
                containerFormat = entry.TechSpecs.ContainerFormat,
                fileSizeGb      = entry.TechSpecs.FileSizeGb,
            },
            ["changesList"]       = entry.ChangesList,
            ["numberOfCuts"]      = entry.NumberOfCuts,
            ["numberOfAdditions"] = entry.NumberOfAdditions,
            ["ifdbRatingRaw"]     = entry.IfdbRatingRaw,
            ["ifdbRatingCount"]   = entry.IfdbRatingCount,
            ["editorRating"]      = entry.EditorRating,
            ["editorRatingCount"] = entry.EditorRatingCount,
            ["userRating"]        = entry.UserRating,
            ["userRatingCount"]   = entry.UserRatingCount,
            // Chronicle's ratings contract: the two scores stay apart, each out of 10 with its review count.
            ["ratings"]           = FanEditRatings(entry),
            ["ifdbAwards"]        = entry.IfdbAwards,
            ["ifdbId"]            = entry.IfdbId,
            ["ifdbUrl"]           = url,
            ["ifdbPublishedDate"] = entry.IfdbPublishedDate,
            ["distributionLinks"] = entry.DistributionLinks,
        };

        return new MediaMetadata
        {
            Title            = entry.Title,
            Overview         = entry.Overview,
            Year             = entry.Year,
            RuntimeMinutes   = entry.RuntimeMinutes,
            PosterUrl        = entry.PosterUrl,
            Genres           = entry.Genres,
            Rating           = entry.Rating,
            Tags             = entry.Tags,
            ExternalId       = UrlToExternalId(url),
            ExtendedData     = JsonSerializer.SerializeToElement(extData),
            AdditionalImages = entry.AdditionalImages
                .Select(u => new AdditionalImage { Url = u, Type = "Screenshot" })
                .ToList(),
        };
    }

    /// <summary>The Trusted Reviewers' and the users' scores as separate contract entries (variants "reviewers" and "users"); none when absent.</summary>
    internal static List<Dictionary<string, object?>> FanEditRatings(FanEditEntry entry)
    {
        var list = new List<Dictionary<string, object?>>();
        if (entry.EditorRating is { } e)
            list.Add(new() { ["key"] = "ifdb", ["variant"] = "reviewers", ["value"] = e, ["scale"] = 10, ["votes"] = entry.EditorRatingCount });
        if (entry.UserRating is { } u)
            list.Add(new() { ["key"] = "ifdb", ["variant"] = "users", ["value"] = u, ["scale"] = 10, ["votes"] = entry.UserRatingCount });
        return list;
    }
}
