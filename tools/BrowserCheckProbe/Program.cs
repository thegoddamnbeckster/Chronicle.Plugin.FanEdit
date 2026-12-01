using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace BrowserCheckProbe;

/// <summary>
/// Usage: BrowserCheckProbe.exe &lt;result-file&gt;
/// 1. Shows a window on fanedit.org's login page so a person can complete the human check and sign in.
/// 2. When the WordPress login cookie appears, hides the window and makes ONE page request from inside the same browser.
/// 3. If that request is answered with the human check again, shows the window again and waits for the person.
/// Writes a small JSON report to the result file. The report never contains the person's credentials or cookies.
/// </summary>
internal static class Program
{
    private const string Home      = "https://www.fanedit.org/";
    private const string LoginUrl  = "https://www.fanedit.org/wp-login.php";
    private const string ProbeUrl  = "https://www.fanedit.org/?s=star+wars";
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
        private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
        private readonly string _resultPath;
        private readonly System.Windows.Forms.Timer _poll = new() { Interval = 1500 };
        private readonly DateTime _started = DateTime.UtcNow;
        private readonly List<string> _events = [];
        private bool _loggedIn, _probing, _finished;
        private int _challengeShownCount;
        public int ExitCode { get; private set; } = 1;

        public ProbeForm(string resultPath)
        {
            _resultPath = resultPath;
            Text = WindowTitle;
            Width = 900; Height = 760;
            StartPosition = FormStartPosition.CenterScreen;
            Controls.Add(_web);
            Load += async (_, _) => await StartAsync();
            FormClosing += (_, e) =>
            {
                if (!_finished) Finish("window-closed-before-verification", 2);
            };
            _poll.Tick += async (_, _) => await TickAsync();
        }

        private void Note(string what) => _events.Add($"{(DateTime.UtcNow - _started).TotalSeconds:0}s {what}");

        private async Task StartAsync()
        {
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Chronicle.FanEdit.Browser", "profile");
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            await _web.EnsureCoreWebView2Async(env);
            _web.CoreWebView2.WebMessageReceived += (_, e) => OnMessage(e.TryGetWebMessageAsString());
            Note("browser ready; opening the login page");
            _web.CoreWebView2.Navigate(LoginUrl);
            _poll.Start();
        }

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
            if (_finished || _probing) return;
            if (DateTime.UtcNow - _started > TimeSpan.FromMinutes(10)) { Finish("timed-out-waiting-for-the-person", 3); return; }
            try
            {
                var title = await TitleAsync();
                var challenge = title.Contains("Just a moment", StringComparison.OrdinalIgnoreCase);
                if (challenge && _challengeShownCount == 0) Note("the human check is showing");
                if (challenge) _challengeShownCount = Math.Max(_challengeShownCount, 1);

                if (!_loggedIn && await HasLoginCookieAsync())
                {
                    _loggedIn = true;
                    Note("signed in; hiding the window and making one request from the hidden browser");
                    Hide();
                    _probing = true;
                    _web.CoreWebView2.Navigate(Home);                       // a page of the site, so the request below is same-origin
                    await Task.Delay(2500);
                    await ProbeAsync();
                }
            }
            catch (Exception ex)
            {
                Note("poll error: " + ex.GetType().Name);
            }
        }

        private async Task ProbeAsync()
        {
            // One request, made by the page itself with the browser's own cookies. The answer comes back through postMessage
            // because ExecuteScriptAsync does not wait for a promise.
            var script = "fetch('" + ProbeUrl + "',{credentials:'include'}).then(async r=>{const t=await r.text();" +
                         "window.chrome.webview.postMessage(JSON.stringify({status:r.status,length:t.length," +
                         "title:((t.match(/<title>([\\s\\S]*?)<\\/title>/i)||[])[1]||'').trim().slice(0,80)," +
                         "challenge:/Just a moment|challenge-platform/i.test(t)," +
                         "resultsFound:/class=\"[^\"]*(post|entry|result)/i.test(t)}));})" +
                         ".catch(e=>window.chrome.webview.postMessage(JSON.stringify({error:String(e)})));";
            await _web.CoreWebView2.ExecuteScriptAsync(script);
        }

        private void OnMessage(string json)
        {
            if (_finished) return;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("challenge", out var ch) && ch.GetBoolean())
            {
                Note("the hidden request was answered with the human check; showing the window again");
                _challengeShownCount++;
                _probing = false; _loggedIn = false;
                Show(); Activate();
                _web.CoreWebView2.Navigate(Home);
                return;
            }
            Note("probe answered: " + json);
            Finish("ok", 0, json);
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
                timesTheCheckWasShown = _challengeShownCount,
                events = _events,
            };
            File.WriteAllText(_resultPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Close();
        }
    }
}
