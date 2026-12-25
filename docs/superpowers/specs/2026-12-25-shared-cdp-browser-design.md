# Shared CDP browser — design

## Intent

One headless Edge instance shared by all browser-dependent media providers (currently
Alloha TV and Zetflix), instead of one process per request per provider. Benefits: no
cold-start per request, Zetflix's `wd_approval` cookie survives across requests (persistent
profile, ~13h TTL → far fewer wall re-passes and less rate-limiter exposure), one process
instead of N.

## Goals / non-goals

- Goals: lazy single launch; per-request page leases (tabs) closed on dispose; persistent
  shared profile; automatic respawn after crash; idle shutdown after 8h without open tabs;
  migrate Alloha + Zetflix onto it.
- Non-goals: concurrency cap/queue (tabs are cheap enough, requests are cached), proxy
  rotation, multi-browser pools, Playwright.

## Constraints

- Raw CDP only (no Playwright dependency) — matches the existing `AllohaCdpClient` /
  `ZetflixCdpClient` skeletons.
- Providers keep their current failure behavior: browser unavailable → no streams.
- Existing env vars keep working: `ZETFLIX_EDGE_PATH` / `ALLOHA_EDGE_PATH` (binary),
  `ALLOHA_EDGE_PROFILE` (profile dir). New generic override: `VOID_CDP_EDGE_PATH`.

## Approaches considered

1. **Singleton `SharedCdpBrowser` + `CdpPage` leases** (chosen): one process, one browser
   websocket, receive loop dispatches responses by global msg id and events by sessionId;
   each request gets `Target.createTarget` + flattened attach.
2. Keep per-provider processes, only share the profile dir: cookies reused but N processes
   and N cold starts remain — doesn't deliver the keep-alive.
3. Playwright-based pool: heavier dependency, rewrites both providers — rejected.

## Design

`Providers/Cdp/SharedCdpBrowser.cs` (DI singleton, `IHostedService` for shutdown):

- `AcquirePageAsync(ct)` → `CdpPage` lease: launches the browser on first use (edge path:
  `VOID_CDP_EDGE_PATH` → `ZETFLIX_EDGE_PATH` → `ALLOHA_EDGE_PATH` → standard candidates;
  profile: `ALLOHA_EDGE_PROFILE` → `%TEMP%\void-cdp-edge`, persistent), creates an
  about:blank target, attaches flattened, enables `Network`/`Runtime`/`Page` on the session.
- One `ClientWebSocket` + receive loop: `id` → pending TCS (global msgId); `method` +
  `sessionId` → owning page's event dispatch. Loop exit = browser dead → next acquire
  respawns (launch serialized by a semaphore).
- Idle shutdown: when the last page is released, an 8h one-shot timer starts; on fire the
  process is killed and the browser marked unlaunched. Any acquire cancels/resets it.
- Host shutdown: `StopAsync` kills the process.

`Providers/Cdp/CdpPage.cs` (lease, `IAsyncDisposable`):

- `NavigateAsync(url, referer)`, `WaitForHtmlAsync(pred, timeout, ct)`, `HtmlAsync()`,
  `EvaluateAsync(expr)`, `AddScriptOnNewDocumentAsync(src)`, `SendAsync(method, params)`,
  `event Action<string, JsonElement> Event` (CDP events for this session).
- Dispose: `Target.closeTarget` (closes just this tab — "close unused tabs").

Migration:

- **Zetflix**: delete `ZetflixCdpClient`; `ZetflixCdnProvider` injects `SharedCdpBrowser`,
  acquires a page per `GetStreams`; `GetObrutStreamsAsync`/`GetVideodbStreamsAsync` take the
  page. Logic unchanged.
- **Alloha**: `AllohaCdpClient` keeps its public API (`LaunchAsync(playerUrl, bearer,
  logger)`, `GetBnsiRequestAsync`) but is built on a `CdpPage`: extra headers
  (Authorization/Referer/Origin), the `/bnsi` XHR hook via `AddScriptOnNewDocument`,
  about:blank + injected iframe, `contextIds` tracked from page events. Provider code
  unchanged.

## Verification

- Full unit suite passes (no new parser logic; `PickEpisode`/decode tests untouched).
- Live smoke: server on :5199, `/stream/movie/kp447301` (Zetflix) twice — second request
  must reuse the browser (debug log) and still return streams; Alloha smoke via its stream
  endpoint.

## Left to the builder

- Exact timer/dispose plumbing, log messages, naming.