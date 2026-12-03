using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Chronicle.Plugins;

namespace Chronicle.Plugin.FanEdit;

/// <summary>One page loaded by the browser helper.</summary>
internal sealed record BrowserPage(int Status, string Url, string Body, string? RetryAfter = null);

/// <summary>The running helper, as the session sees it.</summary>
internal interface IBrowserProcess : IDisposable
{
    TextWriter Input { get; }
    TextReader Output { get; }
}

/// <summary>
/// Talks to the browser helper: starts it when a page is wanted, hands it the login once, asks for pages one at a time and turns what
/// goes wrong into the host's terms. A person is only ever needed inside work a person started.
/// </summary>
internal sealed class FanEditBrowserSession : IDisposable
{
    internal const string PluginId = "chronicle.plugin.fanedit";

    private readonly Func<IBrowserProcess> _start;
    private readonly string _user, _password;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Action? _onPage;

    private IBrowserProcess? _process;
    private int _nextId;
    private volatile bool _disposed;
    private DateTime _declinedUntilUtc = DateTime.MinValue;
    private string _declinedWhy = "";

    /// <summary>How long the helper may say nothing while it is working, and while a person has the window.</summary>
    internal TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(100);
    internal TimeSpan PersonLimit { get; init; } = TimeSpan.FromMinutes(11);
    /// <summary>After a window is closed or left unanswered, calls that follow at once do not open another.</summary>
    internal TimeSpan DeclinedPause { get; init; } = TimeSpan.FromSeconds(30);

    public FanEditBrowserSession(Func<IBrowserProcess> start, string user, string password, Action? onPage = null)
    {
        _start = start; _user = user; _password = password; _onPage = onPage;
    }

    public async Task<BrowserPage> FetchAsync(Uri url, CancellationToken ct)
    {
        if (!PluginCallContext.IsPersonStarted)
            throw Stop("FanEdit signs in through a browser window, which only opens for work you start yourself. Run a FanEdit task or " +
                       "Refresh the item to continue.");

        await _gate.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow < _declinedUntilUtc) throw Stop(_declinedWhy);
            // A helper that finished on its own (idle, or an earlier failure) is replaced once.
            for (var attempt = 0; ; attempt++)
            {
                if (_disposed) throw Stop("FanEdit was reconfigured or removed while it was working.");
                var fresh = _process is null;
                try { return await ExchangeAsync(url, ct); }
                catch (HelperGoneException) when (!fresh && attempt == 0) { Drop(); }
                catch (HelperGoneException) { Drop(); throw Stop("The FanEdit browser helper stopped unexpectedly."); }
            }
        }
        catch (OperationCanceledException) { Drop(); throw; }
        finally { _gate.Release(); }
    }

    private sealed class HelperGoneException : Exception;

    private async Task<BrowserPage> ExchangeAsync(Uri url, CancellationToken ct)
    {
        var id = ++_nextId;
        try
        {
            if (_process is null)
            {
                _process = _start();
                await ReadUntilAsync(null, ct);                                       // ready
                await SendAsync(new { t = "login", user = _user, password = _password });
            }
            await SendAsync(new { t = "fetch", id, url = url.AbsoluteUri });
        }
        catch (IOException) { throw new HelperGoneException(); }

        var answer = await ReadUntilAsync(id, ct);
        var page = new BrowserPage(answer.GetProperty("status").GetInt32(), answer.GetProperty("url").GetString() ?? url.AbsoluteUri,
            answer.GetProperty("body").GetString() ?? "",
            answer.TryGetProperty("retryAfter", out var wait) && wait.ValueKind == JsonValueKind.String ? wait.GetString() : null);
        _onPage?.Invoke();
        return page;
    }

    private async Task SendAsync(object message)
    {
        var process = _process ?? throw new HelperGoneException();
        await process.Input.WriteLineAsync(JsonSerializer.Serialize(message));
        await process.Input.FlushAsync();
    }

    /// <summary>Reads until "ready" (no id) or the result for <paramref name="id"/>.</summary>
    private async Task<JsonElement> ReadUntilAsync(int? id, CancellationToken ct)
    {
        var limit = SilenceLimit;
        while (true)
        {
            string? line;
            var process = _process ?? throw new HelperGoneException();
            try { line = await process.Output.ReadLineAsync(ct).AsTask().WaitAsync(limit, ct); }
            catch (TimeoutException) { Drop(); throw Stop("The FanEdit browser helper stopped answering."); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { throw new HelperGoneException(); }
            if (line is null) throw new HelperGoneException();

            JsonElement message;
            try { using var doc = JsonDocument.Parse(line); message = doc.RootElement.Clone(); }
            catch (JsonException) { continue; }
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("t", out var type)) continue;

            switch (type.GetString())
            {
                case "ready" when id is null:
                    return message;
                case "state":
                    limit = message.GetProperty("value").GetString() == "needs-human" ? PersonLimit : SilenceLimit;
                    break;
                case "result" when id is not null && message.GetProperty("id").GetInt32() == id:
                    return message;
                case "error":
                    var code = message.GetProperty("code").GetString();
                    var text = message.GetProperty("message").GetString() ?? "The FanEdit browser helper failed.";
                    // One page that would not load is an ordinary network failure; everything else ends the run.
                    if (code == "fetch-failed") throw new HttpRequestException(text);
                    Drop();
                    if (code is "window-closed" or "timeout")
                    {
                        _declinedWhy = "FanEdit sign-in was not completed. " + text;
                        _declinedUntilUtc = DateTime.UtcNow + DeclinedPause;
                        throw Stop(_declinedWhy);
                    }
                    throw Stop(text);
            }
        }
    }

    private static PluginRunStoppedException Stop(string message) => new(PluginId, message);

    private void Drop() => Interlocked.Exchange(ref _process, null)?.Dispose();

    public void Dispose()
    {
        _disposed = true;
        Drop();
    }

    // ── The real helper ───────────────────────────────────────────────────

    /// <summary>Why a browser window cannot be used here, or null when it can.</summary>
    internal static string? WhyUnavailable(string? helperDll)
    {
        if (!OperatingSystem.IsWindows())
            return "Signing in through a browser window works only when Chronicle runs on Windows.";
        if (!Environment.UserInteractive)
            return "Signing in through a browser window needs Chronicle to run in your Windows desktop session, not as a service.";
        if (helperDll is null || !File.Exists(helperDll))
            return "The browser helper is missing from the plugin's folder. Reinstall the FanEdit plugin.";
        return null;
    }

    internal static IBrowserProcess StartHelper(string helperDll, string profileFolder)
    {
        if (WhyUnavailable(helperDll) is { } why) throw Stop(why);
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? (File.Exists(installed) ? installed : "dotnet"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(helperDll)!,
        };
        start.ArgumentList.Add(helperDll);
        start.ArgumentList.Add(profileFolder);
        try { return new HelperProcess(Process.Start(start)!); }
        catch (System.ComponentModel.Win32Exception) { throw Stop("The .NET runtime could not be started for the FanEdit browser helper."); }
    }

    private sealed class HelperProcess(Process process) : IBrowserProcess
    {
        public TextWriter Input => process.StandardInput;
        public TextReader Output => process.StandardOutput;

        public void Dispose()
        {
            // Closing its input asks the helper to put the browser away and leave; it is ended only if it does not.
            try { process.StandardInput.Close(); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException) { /* already gone */ }
            try
            {
                if (!process.WaitForExit(3000))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);                       // its files are free once this returns
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
            process.Dispose();
        }
    }
}

/// <summary>Lets the plugin's existing HTTP code read its pages through the browser session.</summary>
internal sealed class FanEditBrowserHandler(FanEditBrowserSession session) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!;
        if (request.Method != HttpMethod.Get || url.Scheme != Uri.UriSchemeHttps ||
            !(url.Host.Equals("fanedit.org", StringComparison.OrdinalIgnoreCase) || url.Host.EndsWith(".fanedit.org", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The browser session only reads pages from fanedit.org.");

        var page = await session.FetchAsync(url, cancellationToken);
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)page.Status)
        {
            Content = new StringContent(page.Body, Encoding.UTF8, "text/html"),
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, page.Url),
        };
        if (page.RetryAfter is { } wait) response.Headers.TryAddWithoutValidation("Retry-After", wait);   // the site's pace is followed here too
        return response;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) session.Dispose();
        base.Dispose(disposing);
    }
}
