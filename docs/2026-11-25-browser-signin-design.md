# FanEdit: sign-in through a real browser window, with the human check done by the person

Status: built in 1.3.0 (2026-12-03). Where the build differs from the text below:
- The existing scraping code was kept: an `HttpMessageHandler` (`FanEditBrowserHandler`) stands in for `IPageFetcher`.
- The helper (`helper/`) loads pages by navigating, and is run as `dotnet <dll>` so every file it executes is a DLL that Chronicle's
  plugin file check covers.
- The login form is filled in; the helper never presses Log In.
- "Work a person started" is `PluginCallContext.IsPersonStarted` (Chronicle 0.20.102), and a declined window throws
  `PluginRunStoppedException`.
- The browser profile in `%LOCALAPPDATA%` is not removed when the plugin is uninstalled.
Date: 2026-11-25. Plugin: `chronicle.plugin.fanedit`.

## 1. Problem

fanedit.org's login page now answers every non-browser client with a Cloudflare managed challenge (HTTP 403, `Cf-Mitigated: challenge`, a
"Just a moment..." page). The plugin's `HttpClient` cannot answer it, so all FanEdit lookups fail. v1.2.1 made that failure honest (it names
the human check and holds requests for an hour) but does not fix it.

## 2. Rules this design must keep

1. **A person passes the check. Chronicle never does, and never tries to.** No solving service, no stealth or fingerprint tricks, no replaying
   a challenge. Where a check cannot be answered the sync stops and says so.
2. **No cookie copying.** Nothing is exported from the browser, pasted by the person, or sent to Chronicle. The browser session stays inside
   the helper's own profile folder.
3. **No new place that stores credentials.** The username and password stay where they already are (the plugin's encrypted settings).
4. **Follow the site's pace.** The existing one-request-per-second floor applies to every request the helper makes. Nothing runs in the
   background while nobody is there to answer a check.
5. **Opt in, and easy to turn off.** A plugin setting "Sign in through a browser window" (default off). The site's terms are the owner's call;
   the plugin says so on the setting.

## 3. Why the work has to happen inside the browser

Cloudflare's clearance is tied to the browser that earned it (its address, User-Agent and TLS fingerprint). Chronicle's own `HttpClient` cannot
reuse it, so every request after the check has to be made by that same browser. A visible window is needed only for the check itself.

## 4. Parts

```
Chronicle (plugin DLL)                                Helper process (one per sync run)
  FanEditMetadataProvider                               Chronicle.Plugin.FanEdit.Browser.exe  (WinForms + WebView2)
    IPageFetcher  --HttpPageFetcher--> HttpClient         - owns the window and the WebView2 profile
                  --BrowserPageFetcher-- stdin/stdout --> - shows or hides the window
                                          JSON lines       - performs fetches from inside the page
```

- **Helper** ships in the plugin zip under `browser/`. It is a separate process so a hung or crashed browser cannot take Chronicle down, and so
  it can own a window on the person's desktop.
- **Profile folder:** `%LOCALAPPDATA%\Chronicle.FanEdit.Browser\profile`. Cloudflare's pass and the WordPress login live here and nowhere
  else. Later runs reuse them, so the window appears only when the site asks.
- **IPageFetcher** (new, in the plugin): `Task<FetchResult> GetAsync(string url, CancellationToken ct)` returning status, body and a
  `HumanCheck` flag. `HttpPageFetcher` is today's behaviour. `BrowserPageFetcher` talks to the helper. `FanEditScraper` and
  `FanEditAuthService` use the interface, so parsing is unchanged.

## 5. Flow

```
sync (started by the person) -> plugin starts helper -> helper opens window on the login page
   NeedsHuman : window visible, title "fanedit.org - complete the check and sign in. This window closes by itself."
                the helper fills the username and password into the site's own form (see 7); the person clicks the check and, if
                needed, the login button
   Working    : window hidden; helper performs fetches one at a time, >= 1 s apart
   NeedsHuman : any answer that is the check again -> window shown again, the failed request waits, then is retried once
   Done       : plugin sends "bye"; helper closes the browser and exits (profile kept)
```

States and what the person sees:

| State | Window | Ends when |
|---|---|---|
| Starting | none | browser ready (WebView2 runtime present) |
| NeedsHuman | visible, in front | login cookie present and the page is not the check, or 10 minutes, or the person closes it |
| Working | hidden | all fetches done, cancelled, or a check appears |
| Failed | none | plugin reports why |

If the person closes the window while it is needed: the run ends with "verification was not completed" (no retry loop, no hold).
If 10 minutes pass: same, "timed out waiting for the check".

## 6. Detecting the check again

A fetched answer counts as the check when any of: response header `cf-mitigated` contains `challenge`; status 403 or 503 with a body containing
"Just a moment" or `challenge-platform`; or the page title is "Just a moment...". Detection is done inside the page (same-origin headers are
readable). The helper does not try to interpret or advance the challenge.

## 7. Prefilling the login

The plugin already holds the username and password. It sends them to the helper once, over the helper's standard input as a JSON message, never
on the command line, in an environment variable, or in a log. The helper injects them into the fields of the site's own login form
(`#user_login`, `#user_pass`) and leaves the human check and the submit to the person. After the person passes the check the helper may click the
form's own submit button once. If the form has changed (fields not found) the helper leaves it empty and the person types as usual. The helper
clears the values from memory after use. Credentials are never written to the profile folder by the helper (the browser's own password
manager is disabled for this profile).

## 8. Protocol (JSON lines, one object per line)

Plugin to helper: `{"t":"login","user":"...","password":"..."}`, `{"t":"fetch","id":7,"url":"https://www.fanedit.org/..."}`, `{"t":"bye"}`.
Helper to plugin: `{"t":"ready"}`, `{"t":"state","value":"needs-human"|"working"}`, `{"t":"result","id":7,"status":200,"body":"...","humanCheck":false}`,
`{"t":"error","code":"window-closed"|"timeout"|"no-webview2"|"not-interactive"|"crashed","message":"..."}`.
URLs are limited to `https://www.fanedit.org/`; the helper refuses anything else. Bodies are capped (2 MB). The helper never sends cookies.

## 9. When a window may appear

Only a sync the person starts may show a window. The plugin needs to know that a call is person-initiated; background enrichment (which runs
without anyone present) keeps the v1.2.1 behaviour: do not contact the site, say the check is needed, hold for an hour. Open question: how the
host tells the plugin that a call belongs to a manually started task (see 12).

## 10. Where it cannot work, and what happens

- **No WebView2 runtime, or no interactive desktop** (Chronicle running as a service, in Docker, or on Linux/macOS): the helper (or the plugin
  before starting it) reports `no-webview2` or `not-interactive`, and the plugin says exactly that. v1.2.1 behaviour continues.
- **Helper crashes or hangs:** the plugin kills it after 30 s without a message, reports `crashed`, holds for an hour.
- **Two syncs at once:** one helper, requests serialised through the existing rate limiter.
- **Cloudflare refuses the embedded browser** (a loop the person cannot pass): the 10-minute timeout ends the run; the plugin says so. This is
  the main unknown, and the probe exists to answer it before anything else is built.

## 11. Testing

- Unit: `IPageFetcher` fake; protocol parsing and the state machine with a fake helper stream; detection of the check from header, status and
  body; closing early and timeout paths; URL allow-list; credentials never appear in logs or exceptions (extend `SecretProofTests`).
- Probe (manual, needs a person): `tools/BrowserCheckProbe` opens the window, waits for sign-in, hides, makes one request, reports
  `ok` / `window-closed-before-verification` / `timed-out-waiting-for-the-person` and whether the check was shown again.
- Not automatable: passing the check itself.

## 12. Open questions

1. Answered 2026-12-03: yes. A person passed the check and signed in inside WebView2, and a later run on the same profile loaded a search page
   from the hidden window (HTTP 200, no check). Still unknown: how long that pass lasts. A `fetch` from inside the page failed (fanedit.org uses
   more than one host name), so the helper should load pages by navigating.
2. How does a plugin learn that a call comes from a manually started task? The host's task run and `run_confirmation` flow may already carry it.
3. Does the plugin loader allow an executable and its WebView2 files inside the plugin folder, and does uninstalling remove them?
4. The site's terms on automated requests from a verified browser: the owner's call, with a pointer on the setting.

## 13. Build order (after the probe says yes)

1. `IPageFetcher` and `HttpPageFetcher`, no behaviour change, tests.
2. Helper project with the state machine and protocol, fake-stream tests.
3. `BrowserPageFetcher`, the setting, and the manual-sync-only rule.
4. Prefill, close-early and timeout paths, `SecretProofTests`.
5. Packaging, release, a real run with the person present.
