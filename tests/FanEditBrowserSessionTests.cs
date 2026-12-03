using System.Text.Json;
using System.Threading.Channels;
using Chronicle.Plugins;
using Xunit;

namespace Chronicle.Plugin.FanEdit.Tests;

/// <summary>The plugin's side of the browser helper, against a scripted stand-in: no browser and no network.</summary>
public sealed class FanEditBrowserSessionTests
{
    private const string Password = "pw-do-not-leak-7731";
    private static readonly Uri Page = new("https://fanedit.org/some-edit/");

    private sealed class FakeHelper : IBrowserProcess
    {
        private readonly Channel<string?> _out = Channel.CreateUnbounded<string?>();
        public List<string> Received { get; } = [];
        public bool Disposed { get; private set; }
        public TextWriter Input { get; }
        public TextReader Output { get; }

        /// <summary>What to say when asked for a page: given the request id.</summary>
        public Func<int, string?[]> OnFetch { get; set; } = id => [Result(id)];

        public FakeHelper()
        {
            Input = new Writer(this);
            Output = new Reader(_out.Reader);
            Say("""{"t":"ready"}""");
        }

        public void Say(string? line) => _out.Writer.TryWrite(line);

        public static string Result(int id) =>
            JsonSerializer.Serialize(new { t = "result", id, status = 200, url = Page.AbsoluteUri, body = "<html>ok</html>" });

        private void Take(string line)
        {
            Received.Add(line);
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.GetProperty("t").GetString() == "fetch")
                foreach (var reply in OnFetch(doc.RootElement.GetProperty("id").GetInt32())) Say(reply);
        }

        public void Dispose() => Disposed = true;

        private sealed class Writer(FakeHelper owner) : StringWriter
        {
            public override Task WriteLineAsync(string? value) { owner.Take(value!); return Task.CompletedTask; }
            public override Task FlushAsync() => Task.CompletedTask;
        }

        private sealed class Reader(ChannelReader<string?> from) : TextReader
        {
            public override ValueTask<string?> ReadLineAsync(CancellationToken ct) => from.ReadAsync(ct);
        }
    }

    private static (FanEditBrowserSession Session, List<FakeHelper> Started) New(Action<FakeHelper>? configure = null)
    {
        var started = new List<FakeHelper>();
        var session = new FanEditBrowserSession(() =>
        {
            var helper = new FakeHelper();
            configure?.Invoke(helper);
            started.Add(helper);
            return helper;
        }, "someone", Password);
        return (session, started);
    }

    [Fact]
    public async Task WorkNobodyStarted_NeverStartsTheHelper()
    {
        var (session, started) = New();

        await Assert.ThrowsAsync<PluginRunStoppedException>(() => session.FetchAsync(Page, default));

        Assert.Empty(started);
    }

    [Fact]
    public async Task APage_ComesBack_AndTheLoginIsSentOncePerHelper()
    {
        var (session, started) = New();
        using var person = PluginCallContext.BeginPersonStarted();

        var first = await session.FetchAsync(Page, default);
        await session.FetchAsync(Page, default);

        Assert.Equal("<html>ok</html>", first.Body);
        var helper = Assert.Single(started);
        Assert.Single(helper.Received, line => line.Contains("\"login\""));
        Assert.Equal(2, helper.Received.Count(line => line.Contains("\"fetch\"")));
    }

    [Fact]
    public async Task ClosingTheWindow_EndsTheRun_AndDoesNotReopenAtOnce()
    {
        var (session, started) = New(h => h.OnFetch = id =>
        [
            """{"t":"state","value":"needs-human"}""",
            JsonSerializer.Serialize(new { t = "error", id, code = "window-closed", message = "The window was closed." }),
        ]);
        using var person = PluginCallContext.BeginPersonStarted();

        var first = await Assert.ThrowsAsync<PluginRunStoppedException>(() => session.FetchAsync(Page, default));
        await Assert.ThrowsAsync<PluginRunStoppedException>(() => session.FetchAsync(Page, default));

        Assert.Contains("The window was closed.", first.Message);
        Assert.DoesNotContain(Password, first.ToString());
        Assert.True(Assert.Single(started).Disposed);
    }

    [Fact]
    public async Task AHelperThatFinishedOnItsOwn_IsStartedAgain()
    {
        var (session, started) = New();
        using var person = PluginCallContext.BeginPersonStarted();
        await session.FetchAsync(Page, default);
        started[0].OnFetch = _ => [null];                    // its output has ended

        var page = await session.FetchAsync(Page, default);

        Assert.Equal(200, page.Status);
        Assert.Equal(2, started.Count);
    }

    [Fact]
    public async Task APageThatWillNotLoad_IsANetworkFailure_NotTheEndOfTheRun()
    {
        var (session, _) = New(h => h.OnFetch = id =>
            [JsonSerializer.Serialize(new { t = "error", id, code = "fetch-failed", message = "The page did not finish loading." })]);
        using var person = PluginCallContext.BeginPersonStarted();

        await Assert.ThrowsAsync<HttpRequestException>(() => session.FetchAsync(Page, default));
    }

    [Fact]
    public async Task TheSitesRetryAfter_ReachesThePlugin()
    {
        var (session, _) = New(h => h.OnFetch = id =>
            [JsonSerializer.Serialize(new { t = "result", id, status = 429, url = Page.AbsoluteUri, body = "", retryAfter = "600" })]);
        using var client = new HttpClient(new FanEditBrowserHandler(session));
        using var person = PluginCallContext.BeginPersonStarted();

        using var response = await client.GetAsync(Page);

        Assert.Equal(TimeSpan.FromSeconds(600), response.Headers.RetryAfter?.Delta);
    }

    [Fact]
    public async Task ADisposedSession_StartsNothing()
    {
        var (session, started) = New();
        using var person = PluginCallContext.BeginPersonStarted();
        session.Dispose();

        await Assert.ThrowsAsync<PluginRunStoppedException>(() => session.FetchAsync(Page, default));

        Assert.Empty(started);
    }

    [Fact]
    public async Task ASilentHelper_IsEnded()
    {
        var started = new List<FakeHelper>();
        var session = new FanEditBrowserSession(() => { var h = new FakeHelper { OnFetch = _ => [] }; started.Add(h); return h; }, "u", Password)
        { SilenceLimit = TimeSpan.FromMilliseconds(100) };
        using var person = PluginCallContext.BeginPersonStarted();

        await Assert.ThrowsAsync<PluginRunStoppedException>(() => session.FetchAsync(Page, default));

        Assert.True(Assert.Single(started).Disposed);
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("http://fanedit.org/")]
    [InlineData("https://fanedit.org.example.com/")]
    public async Task OnlyFaneditPages_ReachTheHelper(string url)
    {
        var (session, started) = New();
        using var client = new HttpClient(new FanEditBrowserHandler(session));
        using var person = PluginCallContext.BeginPersonStarted();

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync(url));

        Assert.Empty(started);
    }
}
