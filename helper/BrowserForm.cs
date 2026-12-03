using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Chronicle.Plugin.FanEdit.Browser;

/// <summary>The window and the browser in it. It stays hidden unless fanedit.org needs a person.</summary>
internal sealed class BrowserForm : Form
{
    private const string LoginUrl    = "https://www.fanedit.org/wp-login.php";
    private const string CookieUrl   = "https://www.fanedit.org/";
    private const string LoginCookie = "wordpress_logged_in_";
    private const int    MaxBody     = 5 * 1024 * 1024;
    private const int    MaxReveals  = 3;
    private static readonly TimeSpan PersonLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LoadLimit   = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan IdleLimit   = TimeSpan.FromMinutes(2);

    private readonly WebView2     _web = new() { Dock = DockStyle.Fill };
    private readonly string       _profile;
    private readonly TextReader   _input;
    private readonly TextWriter   _output;
    private readonly Dictionary<string, Task<DocumentAnswer>> _documents = new(StringComparer.Ordinal);
    private readonly Channel<string?> _lines = Channel.CreateUnbounded<string?>();

    private bool    _mayShow, _started, _loaded, _closedByPerson, _exiting;
    private volatile bool _pluginGone;
    private ulong?  _navigation, _prefilledOn;
    private int     _status;
    private string? _user, _password;

    private sealed record DocumentAnswer(string Body, bool CheckHeader, string? RetryAfter);

    private sealed class HelperFailure(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    public BrowserForm(string profile, TextReader input, TextWriter output)
    {
        _profile = profile; _input = input; _output = output;
        Text = "fanedit.org - complete the check and sign in. This window closes by itself.";
        Width = 900; Height = 760;
        StartPosition = FormStartPosition.CenterScreen;
        MinimizeBox = false;
        Controls.Add(_web);
        FormClosing += (_, e) =>
        {
            if (_exiting) return;
            _closedByPerson = true;
            e.Cancel = true;            // the loop notices, says so, and exits in order
            Hide();
        };
    }

    // Start without ever appearing: the window is created but not shown until a person is needed.
    protected override void SetVisibleCore(bool value)
    {
        if (!IsHandleCreated) CreateHandle();
        base.SetVisibleCore(value && _mayShow);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_started) return;
        _started = true;
        BeginInvoke(async () => await RunAsync());
    }

    private async Task RunAsync()
    {
        try
        {
            ListenToPlugin();
            await StartBrowserAsync();
            Send(new { t = "ready" });
            await ServeAsync();
        }
        catch (WebView2RuntimeNotFoundException) { Fail(null, "no-webview2", "The Microsoft WebView2 runtime is not installed."); }
        catch (HelperFailure ex) { Fail(null, ex.Code, ex.Message); }
        catch (Exception ex) { Fail(null, "crashed", ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            _exiting = true;
            _password = null;
            Close();
            Application.ExitThread();
        }
    }

    private async Task StartBrowserAsync()
    {
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: _profile);
        await _web.EnsureCoreWebView2Async(environment);
        var core = _web.CoreWebView2;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;

        core.NavigationStarting += (_, e) =>
        {
            if (!IsSite(e.Uri)) { e.Cancel = true; return; }
            _navigation = e.NavigationId;
            _loaded = false;
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (e.NavigationId != _navigation) return;       // one this load replaced, or one that was blocked
            _status = e.HttpStatusCode;
            _loaded = true;
        };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.WebResourceResponseReceived += (_, e) =>
        {
            if (IsSite(e.Request.Uri) && e.Request.Method == "GET" && (IsHtml(e.Response) || e.Response.Headers.Contains("Retry-After")))
                _documents[e.Request.Uri] = ReadAnswerAsync(e.Response);
        };

        // While nobody is looking, pictures, video and fonts are not fetched: only the page itself is read.
        foreach (var context in new[] { CoreWebView2WebResourceContext.Image, CoreWebView2WebResourceContext.Media, CoreWebView2WebResourceContext.Font })
            core.AddWebResourceRequestedFilter("*", context);
        core.WebResourceRequested += (_, e) =>
        {
            if (!Visible) e.Response = core.Environment.CreateWebResourceResponse(null, 204, "No Content", "");
        };
    }

    /// <summary>Reads the plugin's messages on a thread of its own, so its going away is noticed even while a page or a person is
    /// being waited for: nothing may keep running, holding the plugin's files, once the plugin has let go.</summary>
    private void ListenToPlugin() => new Thread(() =>
    {
        string? line;
        do
        {
            try { line = _input.ReadLine(); }
            catch (IOException) { line = null; }
            if (line is null) _pluginGone = true;
            _lines.Writer.TryWrite(line);
        } while (line is not null);
    }) { IsBackground = true }.Start();

    private void ThrowIfPluginGone()
    {
        if (_pluginGone) throw new HelperFailure("plugin-gone", "The plugin is no longer listening.");
    }

    private async Task ServeAsync()
    {
        while (true)
        {
            var read = _lines.Reader.ReadAsync().AsTask();
            if (await Task.WhenAny(read, Task.Delay(IdleLimit)) != read) return;      // the sync is over
            var line = await read;
            if (line is null) return;                                                 // the plugin went away

            using var message = JsonDocument.Parse(line);
            var root = message.RootElement;
            switch (root.GetProperty("t").GetString())
            {
                case "login":
                    _user = root.GetProperty("user").GetString();
                    _password = root.GetProperty("password").GetString();
                    break;
                case "fetch":
                    var id = root.GetProperty("id").GetInt32();
                    var url = root.GetProperty("url").GetString() ?? "";
                    try { await FetchAsync(id, url); }
                    catch (HelperFailure ex)
                    {
                        Fail(id, ex.Code, ex.Message);
                        if (ex.Code is "window-closed" or "timeout" or "plugin-gone") return;
                    }
                    break;
                case "bye":
                    return;
            }
        }
    }

    private async Task FetchAsync(int id, string url)
    {
        if (!IsSite(url)) throw new HelperFailure("bad-url", "Only fanedit.org addresses are loaded.");
        if (!await SignedInAsync()) await WaitForPersonAsync(LoginUrl);

        for (var reveal = 0; ; reveal++)
        {
            await NavigateAsync(url);
            var source = _web.CoreWebView2.Source;
            var answer = await AnswerForAsync(source);
            var check = answer?.CheckHeader == true || await IsCheckShowingAsync();
            var signedOut = source.Contains("wp-login.php", StringComparison.OrdinalIgnoreCase);

            if (!check && !signedOut)
            {
                var body = answer?.Body is { Length: > 0 } raw ? raw : await OuterHtmlAsync();
                if (body.Length > MaxBody) throw new HelperFailure("fetch-failed", "The page is larger than expected.");
                Send(new { t = "result", id, status = _status, url = source, body, retryAfter = answer?.RetryAfter });
                return;
            }

            if (reveal >= MaxReveals) throw new HelperFailure("timeout", "fanedit.org keeps asking for its check again.");
            if (signedOut) await ForgetLoginAsync();
            await WaitForPersonAsync(check ? url : LoginUrl);
        }
    }

    /// <summary>Shows the window until a person has passed any check and is signed in, then hides it again.</summary>
    private async Task WaitForPersonAsync(string startAt)
    {
        _closedByPerson = false;
        _mayShow = true;
        Send(new { t = "state", value = "needs-human" });
        TopMost = true;
        Show();
        Activate();
        try
        {
            await NavigateAsync(startAt, allowSlow: true);
            var sentToLogin = startAt == LoginUrl;
            var until = DateTime.UtcNow + PersonLimit;
            while (true)
            {
                if (_closedByPerson) throw new HelperFailure("window-closed", "The window was closed before sign-in was completed.");
                if (DateTime.UtcNow > until) throw new HelperFailure("timeout", "Nobody completed the check and sign-in within ten minutes.");
                ThrowIfPluginGone();
                await Task.Delay(1000);
                if (!_loaded || await IsCheckShowingAsync()) continue;
                if (await SignedInAsync()) return;
                if (_web.CoreWebView2.Source.Contains("wp-login.php", StringComparison.OrdinalIgnoreCase)) await PrefillAsync();
                else if (!sentToLogin) { sentToLogin = true; await NavigateAsync(LoginUrl, allowSlow: true); }
            }
        }
        finally
        {
            _mayShow = false;
            Hide();
            Send(new { t = "state", value = "working" });
        }
    }

    /// <summary>Fills the site's own login form, once each time it is loaded (so what a person then types is left alone). The person
    /// reviews it and presses Log In.</summary>
    private async Task PrefillAsync()
    {
        var page = _navigation;
        if (_prefilledOn == page || _user is null || _password is null) return;
        var script = "(()=>{const u=document.getElementById('user_login'),p=document.getElementById('user_pass');" +
                     "if(!u||!p)return false;u.value=" + JsonSerializer.Serialize(_user) + ";p.value=" + JsonSerializer.Serialize(_password) + ";" +
                     "const r=document.getElementById('rememberme');if(r)r.checked=true;return true;})()";
        if (await _web.CoreWebView2.ExecuteScriptAsync(script) == "true") _prefilledOn = page;
    }

    private async Task NavigateAsync(string url, bool allowSlow = false)
    {
        _documents.Clear();
        _status = 0;
        _loaded = false;
        _navigation = null;
        _web.CoreWebView2.Navigate(url);
        var until = DateTime.UtcNow + LoadLimit;
        while (!_loaded)
        {
            ThrowIfPluginGone();
            if (allowSlow && (_closedByPerson || DateTime.UtcNow > until)) return;   // the person loop decides what happens next
            if (DateTime.UtcNow > until) throw new HelperFailure("fetch-failed", "The page did not finish loading.");
            await Task.Delay(100);
        }
        if (!allowSlow && _status == 0) throw new HelperFailure("fetch-failed", "fanedit.org could not be reached.");
    }

    private async Task<DocumentAnswer?> AnswerForAsync(string url)
    {
        var key = url.Split('#')[0];
        if (!_documents.TryGetValue(key, out var pending)) return null;
        try { return await pending.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (Exception) { return null; }                   // the page as the browser holds it is used instead
    }

    private static bool IsHtml(CoreWebView2WebResourceResponseView response) =>
        response.Headers.Contains("Content-Type") &&
        response.Headers.GetHeader("Content-Type").Contains("text/html", StringComparison.OrdinalIgnoreCase);

    private static async Task<DocumentAnswer> ReadAnswerAsync(CoreWebView2WebResourceResponseView response)
    {
        var check = response.Headers.Contains("cf-mitigated") &&
                    response.Headers.GetHeader("cf-mitigated").Contains("challenge", StringComparison.OrdinalIgnoreCase);
        var retryAfter = response.Headers.Contains("Retry-After") ? response.Headers.GetHeader("Retry-After") : null;
        try
        {
            await using var content = await response.GetContentAsync();
            if (content is null) return new DocumentAnswer("", check, retryAfter);
            using var reader = new StreamReader(content);
            return new DocumentAnswer(await reader.ReadToEndAsync(), check, retryAfter);
        }
        catch (Exception) { return new DocumentAnswer("", check, retryAfter); }
    }

    private async Task<string> ScriptStringAsync(string script) =>
        JsonSerializer.Deserialize<string>(await _web.CoreWebView2.ExecuteScriptAsync(script)) ?? "";

    // The title is translated for some visitors; the object the check page sets up for itself is not.
    private async Task<bool> IsCheckShowingAsync() =>
        await _web.CoreWebView2.ExecuteScriptAsync("document.title.indexOf('Just a moment')>=0||!!window._cf_chl_opt") == "true";

    private Task<string> OuterHtmlAsync() => ScriptStringAsync("document.documentElement.outerHTML");

    private async Task<bool> SignedInAsync()
    {
        var cookies = await _web.CoreWebView2.CookieManager.GetCookiesAsync(CookieUrl);
        return cookies.Any(c => c.Name.StartsWith(LoginCookie, StringComparison.OrdinalIgnoreCase));
    }

    private async Task ForgetLoginAsync()
    {
        var manager = _web.CoreWebView2.CookieManager;
        foreach (var cookie in await manager.GetCookiesAsync(CookieUrl))
            if (cookie.Name.StartsWith(LoginCookie, StringComparison.OrdinalIgnoreCase)) manager.DeleteCookie(cookie);
    }

    private static bool IsSite(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        (u.Host.Equals("fanedit.org", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".fanedit.org", StringComparison.OrdinalIgnoreCase));

    private void Fail(int? id, string code, string message) => Send(new { t = "error", id, code, message });

    private void Send(object message)
    {
        try { _output.WriteLine(JsonSerializer.Serialize(message)); }
        catch (IOException) { /* the plugin went away */ }
    }
}
