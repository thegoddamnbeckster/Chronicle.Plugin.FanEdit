using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace BrowserCheckProbe;

/// <summary>
/// Usage: BrowserCheckProbe.exe &lt;result-file&gt;
/// 1. Shows a window on fanedit.org's login page so a person can complete the human check and sign in.
/// 2. When the WordPress login cookie appears, hides the window and makes ONE page request from inside the same browser.
/// 3. If that page is answered with the human check again, shows the window again and waits for the person.
/// Writes a small JSON report to the result file. The report never contains the person's credentials or cookies.
/// </summary>
internal static class Program
{
    private const string Home      = "https://www.fanedit.org/";
    private const string LoginUrl  = "https://www.fanedit.org/wp-login.php";
    private const string ProbeUrl  = "https://fanedit.org/fanedit-search/tag/originalmovietitle/star-wars/?criteria=2";   // a search the plugin itself makes
    private const string WindowTitle = "fanedit.org - complete the check and sign in. This window closes by itself.";

    [STAThread]
    private static int Main(string[] args)
    {
        var resultPath = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "browser-check-probe-result.json");
        ApplicationConfiguration.Initialize();
        var form = new ProbeForm(resultPath);
        Application.Run(form);
        return form.ExitCode;
    }

    private sealed class ProbeForm : Form
    {
        private const int MaxProbes = 3;
        private static readonly TimeSpan PersonLimit = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(30);

        private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
        private readonly string _resultPath;
        private readonly System.Windows.Forms.Timer _poll = new() { Interval = 1500 };
        private readonly DateTime _started = DateTime.UtcNow;
        private readonly List<string> _events = [];
        private bool _ticking, _pageLoaded, _finished, _closing, _checkShowing;
        private DateTime? _probeSentUtc;
        private int _probes, _timesCheckShown, _lastStatus;
        private string _lastPage = "";
        public int ExitCode { get; private set; } = 1;

        public ProbeForm(string resultPath)
        {
            _resultPath = resultPath;
            Text = WindowTitle;
            Width = 900; Height = 760;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            Controls.Add(_web);
            Load += async (_, _) => await StartAsync();
            Shown += (_, _) => Activate();
            FormClosing += (_, _) =>
            {
                _closing = true;
                if (!_finished) Finish("window-closed-before-verification", 2);
            };
            _poll.Tick += async (_, _) => await TickAsync();
        }

        private void Note(string what) => _events.Add($"{(DateTime.UtcNow - _started).TotalSeconds:0}s {what}");

        private async Task StartAsync()
        {
            try
            {
                var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Chronicle.FanEdit.Browser", "profile");
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
                await _web.EnsureCoreWebView2Async(env);
                var core = _web.CoreWebView2;
                core.NavigationStarting += (_, e) =>
                {
                    _pageLoaded = false;
                    if (!IsSite(e.Uri)) { e.Cancel = true; Note("blocked a navigation away from fanedit.org"); }
                };
                core.NavigationCompleted += (_, e) =>
                {
                    _pageLoaded = true;
                    _lastStatus = e.HttpStatusCode;
                    Note($"page loaded (http {e.HttpStatusCode})");
                };
                core.NewWindowRequested += (_, e) => e.Handled = true;
                core.ProcessFailed += (_, e) => Finish("browser-crashed: " + e.ProcessFailedKind, 5);
                Note("browser ready (WebView2 " + core.Environment.BrowserVersionString + "); opening the login page");
                core.Navigate(LoginUrl);
                _poll.Start();
            }
            catch (WebView2RuntimeNotFoundException) { Finish("no-webview2", 4); }
            catch (Exception ex) { Finish("browser-failed-to-start: " + ex.GetType().Name + ": " + ex.Message, 4); }
        }

        private static bool IsSite(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
            && (u.Host.Equals("www.fanedit.org", StringComparison.OrdinalIgnoreCase)
                || u.Host.Equals("fanedit.org", StringComparison.OrdinalIgnoreCase));

        private async Task<string> TitleAsync()
        {
            var raw = await _web.CoreWebView2.ExecuteScriptAsync("document.title");
            return JsonSerializer.Deserialize<string>(raw) ?? "";
        }

        private async Task<bool> HasLoginCookieAsync()
        {
            var cookies = await _web.CoreWebView2.CookieManager.GetCookiesAsync(Home);
            return cookies.Any(c => c.Name.StartsWith("wordpress_logged_in_", StringComparison.OrdinalIgnoreCase));
        }

        private async Task TickAsync()
        {
            if (_finished || _ticking) return;
            if (_probeSentUtc is { } sent)
            {
                if (DateTime.UtcNow - sent > ProbeLimit) { Finish("probe-got-no-answer", 6); return; }
                if (!_pageLoaded) return;
                _ticking = true;
                try { await ReadProbeAsync(); }
                catch (Exception ex) { Finish("probe-failed: " + ex.GetType().Name, 6); }
                finally { _ticking = false; }
                return;
            }
            if (DateTime.UtcNow - _started > PersonLimit)
            {
                _ticking = true;
                await CaptureCheckAsync();
                Finish("timed-out-waiting-for-the-person", 3);
                return;
            }
            if (!_pageLoaded) return;

            _ticking = true;
            try
            {
                var title = await TitleAsync();
                var check = title.Contains("Just a moment", StringComparison.OrdinalIgnoreCase);
                var signedIn = await HasLoginCookieAsync();
                var page = $"title='{title}' check={check} signedIn={signedIn}";
                if (page != _lastPage) { Note(page); _lastPage = page; }
                if (check && !_checkShowing) _timesCheckShown++;
                _checkShowing = check;

                if (check)
                {
                    if (!Visible) { Note("the check is showing; showing the window"); Show(); Activate(); }
                    return;
                }
                if (!signedIn || !_pageLoaded) return;

                Note("signed in and no check showing; hiding the window");
                Hide();
                StartProbe();
            }
            catch (Exception ex)
            {
                Note("poll error: " + ex.GetType().Name);
            }
            finally { _ticking = false; }
        }

        /// <summary>Saves a picture of the check page if the run ends while it is showing, so "never completed" can be told apart
        /// from "nobody clicked". Only the check page is captured, never a page with a form the person typed into.</summary>
        private async Task CaptureCheckAsync()
        {
            if (!_checkShowing || _web.CoreWebView2 is null || !Visible) return;
            try
            {
                var shot = Path.ChangeExtension(_resultPath, ".png");
                await using var file = File.Create(shot);
                await _web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
                Note("saved a picture of the check: " + shot);
            }
            catch (Exception ex) { Note("could not save a picture: " + ex.GetType().Name); }
        }

        // One page of the site, loaded by the hidden browser itself with its own cookies, as a helper would load it.
        private void StartProbe()
        {
            _probes++;
            _probeSentUtc = DateTime.UtcNow;
            _pageLoaded = false;
            Note("loading one search page in the hidden browser");
            _web.CoreWebView2.Navigate(ProbeUrl);
        }

        private async Task ReadProbeAsync()
        {
            var title = await TitleAsync();
            var check = title.Contains("Just a moment", StringComparison.OrdinalIgnoreCase);
            var raw = await _web.CoreWebView2.ExecuteScriptAsync(
                "({length:document.documentElement.outerHTML.length," +
                "listings:document.querySelectorAll('[class*=jrListingTitle],[class*=jrListing] a').length})");
            using var doc = JsonDocument.Parse(raw);
            var json = JsonSerializer.Serialize(new
            {
                status = _lastStatus, title, challenge = check,
                length = doc.RootElement.GetProperty("length").GetInt32(),
                listings = doc.RootElement.GetProperty("listings").GetInt32(),
            });
            _probeSentUtc = null;
            Note("hidden page answered: " + json);
            if (check)
            {
                if (_probes >= MaxProbes) { Finish("hidden-requests-keep-meeting-the-check", 7, json); return; }
                return;                                   // the next tick sees the check and shows the window
            }
            if (_lastStatus is >= 200 and < 300) Finish("ok", 0, json);
            else Finish("probe-failed", 6, json);
        }

        private void Finish(string outcome, int code, string? probeJson = null)
        {
            if (_finished) return;
            _finished = true; _poll.Stop();
            ExitCode = code;
            var report = new
            {
                outcome,
                probe = probeJson is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(probeJson),
                timesTheCheckWasShown = _timesCheckShown,
                events = _events,
            };
            File.WriteAllText(_resultPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            if (!_closing) BeginInvoke(Close);
        }
    }
}
