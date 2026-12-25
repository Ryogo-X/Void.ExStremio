# Shared CDP Browser Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** One shared headless Edge (lazy-launched, persistent profile, 8h idle shutdown, respawn on crash) serving per-request tab leases to the Alloha and Zetflix providers.

**Architecture:** A DI singleton `SharedCdpBrowser` owns the Edge process + one browser websocket; each request gets a `CdpPage` lease (`Target.createTarget` + flattened session) disposed by closing its tab. The receive loop routes responses by global msg id and events by sessionId.

**Tech Stack:** .NET (net11.0), raw CDP over `ClientWebSocket`, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-25-shared-cdp-browser-design.md`

## Global Constraints

- Raw CDP only — no Playwright/WebDriver dependency.
- Env overrides, in order: edge binary `VOID_CDP_EDGE_PATH` → `ZETFLIX_EDGE_PATH` → `ALLOHA_EDGE_PATH` → standard candidates; profile dir `ALLOHA_EDGE_PROFILE` → `%TEMP%\void-cdp-edge` (persistent, never deleted).
- Idle shutdown: 8h with zero open pages kills the process; next acquire respawns.
- Browser unavailable/crashed → provider returns `[]` (existing behavior), no negative cache change.
- Providers keep their public APIs (`AllohaCdpClient.LaunchAsync(playerUrl, bearer, logger, ct)`, `GetBnsiRequestAsync()`; Zetflix parser statics untouched).

## Review Focus

- Browser crash mid-request: pending CDP calls must not hang forever (30s response timeout already exists; receive-loop exit marks the browser dead) → pinned by Task 1 respawn test.
- Idle shutdown fires and respawn works → pinned by Task 1 test with a 1s timeout.
- Two concurrent requests get isolated tabs (session-scoped headers/events don't leak) → pinned by Task 1 concurrency test.
- Profile persists across browser restarts (Zetflix cookie reuse) → pinned by Task 1 profile-dir assertion + live smoke.
- Host shutdown kills the browser process → `StopAsync` in Task 1, verified by code review (no test: host lifetime).

---

### Task 1: SharedCdpBrowser + CdpPage

**Files:**
- Create: `Void.EXStremio.Web/Providers/Cdp/CdpPage.cs`
- Create: `Void.EXStremio.Web/Providers/Cdp/SharedCdpBrowser.cs`
- Test: `Void.EXStremio.Web.Tests/Unit/SharedCdpBrowserTests.cs`

**Interfaces:**
- Produces:
  - `class CdpPage : IAsyncDisposable` — `Task<JsonDocument> SendAsync(string method, object? @params = null)`; `Task NavigateAsync(string url, string? referer, CancellationToken ct)`; `Task<string?> WaitForHtmlAsync(Func<string,bool> pred, TimeSpan timeout, CancellationToken ct)`; `Task<string?> HtmlAsync()`; `Task EvaluateAsync(string expression)`; `Task AddScriptOnNewDocumentAsync(string source)`; `event Action<string, JsonElement>? Event` (method, params — session-scoped CDP events); `string TargetId`.
  - `class SharedCdpBrowser : IHostedService, IAsyncDisposable` — ctor `(ILogger logger, TimeSpan? idleTimeout = null)`; `Task<CdpPage?> AcquirePageAsync(CancellationToken ct)` (null only when no edge binary found); `ValueTask DisposeAsync()`; `internal static string? ResolveEdgePath()`; `internal static string ResolveProfileDir()`.

- [ ] **Step 1: Write the failing tests** — `SharedCdpBrowserTests`:
  - `ResolveEdgePath_PrefersVoidCdpEnv`: set `VOID_CDP_EDGE_PATH` to a temp file → returns it; unset → falls back (on this machine returns the Edge path, non-null).
  - `ResolveProfileDir_UsesAllohaEnv`: `ALLOHA_EDGE_PROFILE` set → that dir; unset → `%TEMP%\void-cdp-edge`.
  - `Acquire_Release_Respawns_AfterIdleShutdown`: browser with `idleTimeout: 1s`; acquire page → `Target.getTargets` shows the page; dispose page → target gone; wait ~2.5s → internal process dead (assert via a second acquire succeeding and `proc.Id` differing — expose `internal int ProcessId`); acquire again → new process.
  - `ConcurrentPages_AreIsolated`: two pages acquired concurrently; each sets its own `Network.setExtraHTTPHeaders` Referer and navigates to `data:` pages with distinct markers; `HtmlAsync` on each returns its own marker.
  Run: `dotnet test --filter FullyQualifiedName~SharedCdpBrowserTests` → FAIL (types missing).

- [ ] **Step 2: Implement `CdpPage`** — wraps `(SharedCdpBrowser browser, string sessionId, string targetId)`; `SendAsync` delegates to the browser with its sessionId stamped; `Event` fired from the browser's receive loop for messages carrying this sessionId; `DisposeAsync` → `Target.closeTarget` + `Target.detachFromTarget` (best-effort), notifies the browser to reset the idle timer. `NavigateAsync` sets `Network.setExtraHTTPHeaders` Referer when provided, then `Page.navigate`. `WaitForHtmlAsync`/`HtmlAsync`/`EvaluateAsync`/`AddScriptOnNewDocumentAsync` port verbatim from `ZetflixCdpClient` (lines 115–149), session-scoped.

- [ ] **Step 3: Implement `SharedCdpBrowser`** — port the process launch from `ZetflixCdpClient.LaunchAsync` (lines 50–72) with: `ResolveEdgePath()` (env order above), `ResolveProfileDir()` (persistent, `--user-data-dir` points at it, never deleted), `--remote-debugging-port=0` + `DevToolsActivePort` handshake. One `ClientWebSocket` + `ReceiveLoopAsync`: `id` → `outputs` TCS (global `msgId`); `method`+`sessionId` → owning page's `Event`. Loop exit → `MarkDead()` (kill process, null state). `AcquirePageAsync`: semaphore-guarded; if dead/unlaunched → launch + connect; `Target.createTarget` (about:blank) → `Target.attachToTarget` flatten → `CdpPage`; enables `Network`/`Runtime`/`Page` on the session; resets the idle timer. Idle timer: `System.Threading.Timer` one-shot, `idleTimeout ?? 8h`, started when the open-page count hits 0; on fire → `MarkDead()`. `StopAsync`/`DisposeAsync` → kill. Log at Debug on launch/reuse/shutdown so the live smoke can verify reuse.

- [ ] **Step 4: Run tests → PASS**, then full suite `dotnet test` → all pass.

- [ ] **Step 5: Commit** — `git add Void.EXStremio.Web/Providers/Cdp Void.EXStremio.Web.Tests/Unit/SharedCdpBrowserTests.cs docs/superpowers && git commit -m "-- added shared cdp browser"`.

---

### Task 2: Migrate Zetflix onto the shared browser

**Files:**
- Modify: `Void.EXStremio.Web/Providers/Media/Zetflix/ZetflixCdnProvider.cs` (ctor + lines 97–111, 133, 292)
- Delete: `Void.EXStremio.Web/Providers/Media/Zetflix/ZetflixCdpClient.cs`
- Test: existing `ZetflixParserTests` (untouched) + live smoke in Task 4.

**Interfaces:**
- Consumes: `SharedCdpBrowser.AcquirePageAsync(ct)` → `CdpPage` (Task 1).

- [ ] **Step 1:** Ctor gains `SharedCdpBrowser cdpBrowser` (DI singleton); field stored. Replace `ZetflixCdpClient.LaunchAsync` (line 97) with `cdpBrowser.AcquirePageAsync(cancellationToken)`; null → same warning + `return []`. `GetObrutStreamsAsync`/`GetVideodbStreamsAsync` take `CdpPage` instead of `ZetflixCdpClient` — call sites unchanged (`NavigateAsync`/`WaitForHtmlAsync`/`EvaluateAsync` exist on the page). Delete `ZetflixCdpClient.cs`. Update the class comment (line 19) to mention the shared browser.
- [ ] **Step 2:** `dotnet build` → 0 errors; `dotnet test --filter ZetflixParserTests` → 12 pass.
- [ ] **Step 3:** Commit — `git commit -am "-- zetflix provider on the shared cdp browser"`.

---

### Task 3: Migrate Alloha onto the shared browser

**Files:**
- Modify: `Void.EXStremio.Web/Providers/Media/AllohaTv/AllohaCdpClient.cs` (whole file)

**Interfaces:**
- Consumes: `SharedCdpBrowser`, `CdpPage` (Task 1). Public API preserved: `static Task<AllohaCdpClient?> LaunchAsync(string playerUrl, string bearer, ILogger logger, CancellationToken ct)`, `Task<string> GetBnsiRequestAsync()`, `IAsyncDisposable`.

- [ ] **Step 1:** `LaunchAsync` gains the browser via an overload or static hook: simplest — `AllohaTvCdnProvider` already constructs the client statically; change `AllohaCdpClient.LaunchAsync(playerUrl, bearer, logger, ct)` to take `SharedCdpBrowser browser` as first parameter and update the single call site (`AllohaTvCdnProvider.cs:172`, injecting `SharedCdpBrowser` into the provider ctor). Internals: acquire a `CdpPage`; `Network.setExtraHTTPHeaders` (Authorization/Referer/Origin — page-scoped now); `Page.addScriptToEvaluateOnNewDocument` hook (existing script verbatim); `Runtime.enable` + subscribe `page.Event` for `Runtime.executionContextCreated` → `contextIds`; navigate about:blank → inject the iframe (existing lines 153–158); `GetBnsiRequestAsync` polls `contextIds` unchanged. Dispose closes the tab (page dispose), NOT the process. Drop `ALLOHA_EDGE_PROFILE`/`ALLOHA_EDGE_PATH`/`FindEdge`/process plumbing (now shared).
- [ ] **Step 2:** `dotnet build` → 0 errors; full suite → pass.
- [ ] **Step 3:** Commit — `git commit -am "-- alloha provider on the shared cdp browser"`.

---

### Task 4: DI registration + live smoke

**Files:**
- Modify: `Void.EXStremio.Web/WebServer.cs` (near line 59)

**Interfaces:**
- Consumes: `SharedCdpBrowser` (Task 1).

- [ ] **Step 1:** `builder.Services.AddSingleton<SharedCdpBrowser>(); builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => sp.GetRequiredService<SharedCdpBrowser>());`
- [ ] **Step 2:** Build; run server (`ServerPort=5199`, background); `curl /stream/movie/kp447301` twice — both return Zetflix streams; second response served without a browser cold start (Debug log "reusing"). Stop server.
- [ ] **Step 3:** Commit — `git commit -am "-- shared cdp browser di registration"`.