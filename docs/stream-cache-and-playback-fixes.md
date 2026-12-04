# Stream cache & playback smoothness — what was changed and why

A reference for anyone (human or AI) working on playback in LinkCloudPlayer.
It records the review of the prefetch buffer (`StreamCacheProxy`) and every
fix made after it: the symptom, the root cause, what changed, where, and how
to check it still works. If something in this area breaks, start here.

Work done on branch `fix-buffer-cacahe-issue`, 2026-11-29, on top of
`8a2c14c buffer cahce issue fix` (which introduced `StreamCacheProxy`).

| Commit | Contents (note: some commit messages don't match their contents) |
|---|---|
| `4427003` fix starting stutter load | §2.1 loading-screen stutter |
| `43cc2d3` fix initial loading screen issue | §2.2 title-bar blink (VideoView → VideoSurface) |
| `5451229` fix some issue | §3.1–3.5 the five important proxy bugs |
| `311716a` some more bug fix | §4 download logging, §3.6 two follow-up fixes found in the logs |
| `9fcf2ec` connection lost reconnect fix | §5 the four small bugs (status, token renewal, file change, file handle reuse) |
| `2c89976` small bugs fix | §6 bright/garbled video after a connection drop (stall hold) |

---

## 1. Architecture (as it is now)

```
LibraryView ──PlayRequested──▶ MainWindow.OpenPlayer
                                 │  shows PlayerLoadingView immediately
                                 │  PlayerEngine.GetAsync()  (shared LibVLC, warmed at startup)
                                 │  StreamCacheProxy.StartAsync(url, renewUrl)  (on the thread pool)
                                 ▼
                     PlayerView (hidden, under the loading view)
                       ├─ VideoSurface      native child HWND; libvlc renders into it
                       ├─ MediaPlayer       plays proxy.Url (http://127.0.0.1:<port>/<secret>)
                       └─ PlayerControlsWindow   separate layered top-level window over the video:
                                                  all UI, startup cover, buffering/stall handling
                     Ready event ─▶ loading view removed, PlayerView made visible

StreamCacheProxy (Services/StreamCacheProxy.cs)
  VLC ──HTTP Range──▶ local TcpListener ──▶ ReadAsync: serve from disk chunk / live chunk / wait
  FetchLoopAsync ──Range requests──▶ origin server; writes 2 MB chunk files to
                                     %TEMP%\LinkCloudPlayer\stream-cache\<session-guid>\
```

Key numbers in `StreamCacheProxy`:

| Constant / field | Value | Meaning |
|---|---|---|
| `ChunkSize` | 2 MB | unit of caching and eviction |
| `MaxReadAheadBytes` | 512 MB | **high-water mark**: download until this far ahead of VLC's read position |
| `_refillChunks` | read-ahead / 8 (64 MB normally) | **low-water gap**: once full, resume only after VLC used this much |
| `MaxCacheBytes` | 4 GB (≤ ¼ of free disk) | disk cap; LRU eviction outside the protected window |
| `MinCacheBytes` | 256 MB | below this free space, no proxy (direct streaming) |
| `MinReadAheadBytes` | 32 MB | below this (after disk-full shrinking) the proxy gives up |
| `StallTimeout` | 20 s | no bytes for this long = network error, retry with backoff (1, 2, 4… max 10 s), forever |
| `PlayerView.NetworkCachingMs` | 1000 ms | VLC's own buffer (kept small on purpose, see comment there) |

Threading model of the proxy: one lock (`_gate`); nothing awaits while
holding it; the change signal (`_changed`) is a `TaskCompletionSource` created
with `RunContinuationsAsynchronously`, so completing it under the lock never
runs continuations inline. The live chunk buffer (`_liveBuffer`) has a single
writer (the downloader) which only writes past `_liveFilled`; readers copy
below `_liveFilled` under the lock. Keep these invariants.

Logs (both size-capped at 5 MB, tokens redacted) — `%APPDATA%\LinkCloudPlayer\`:
- `stream.log` — proxy: one line per download run (§4), errors, stall hold events.
- `vlc.log` — libvlc warnings/errors.

---

## 2. Starting a video: visual glitches

### 2.1 Stutter when the loading screen appears — `4427003`

**Symptom:** a visible hitch/stutter as the loading screen appeared, and a blink when it handed over to the player.

**Causes:**
1. `StartProxyAsync` ran on the UI thread up to its first real await (creating `HttpClient`, first-use JIT of the networking stack), and the rest of `InitAsync` (DriveInfo, CreateDirectory, TcpListener) also continued on the UI thread. That delayed the first frame and stalled the spinner (WPF animations tick on the UI thread).
2. Two loading screens: `PlayerLoadingView` was removed the instant the player was created, but the player's own "Loading..." cover lives in `PlayerControlsWindow`, a separate window created a frame or more later → one blank frame, and the spinner restarted at 0°.
3. The two screens didn't line up: back icon 24 px vs 28 px and 2 px different margin → title/arrow jumped ~4 px. The overlay window was shown *before* being positioned.

**Changes:**
- `MainWindow.OpenPlayer`: proxy started with `Task.Run(...)` (off the UI thread). Loading view and player share one `Grid` (`stage`); the player is inserted **hidden underneath** and the loading view is removed only on `PlayerView.Ready`. (Don't move either into a different parent — unloading `PlayerView` shuts playback down.)
- `PlayerView`: new `Ready` event, raised after the controls window's `ContentRendered` (+1 dispatcher pass), with a 1 s fallback timer. `PositionControls()` is called before `_controls.Show()`.
- New `Views/SpinnerAnimation.cs`: both spinners are phase-locked to one shared clock (negative `BeginTime`), so the handoff is invisible.
- `PlayerLoadingView.xaml`: back button matches `IconButton`/`IconPath` (28 px icon, `Margin="2,0"`), `UseLayoutRounding`/`SnapsToDevicePixels` like the overlay.
- Also fixed: if the engine fails, a proxy that did start is disposed (it used to keep downloading in the background).

### 2.2 Title bar blinks when a video starts — `43cc2d3`

**Symptom:** the window title bar ("Link Cloud Player" → "<title> - Link Cloud Player") visibly blinked at start.

**Cause:** LibVLCSharp.WPF's `VideoView` always creates a private top-level `ForegroundWindow` (for WPF content over the video) and calls `Window.Show()` on it **activated** in its `Loaded` handler, then focuses back. The main window went inactive for a moment → the dark title bar's text dimmed and came back. Confirmed by IL inspection of LibVLCSharp.WPF 3.10.2; the window is private, so it can't be configured.

**Changes:**
- New `Views/VideoSurface.cs`: minimal `HwndHost` creating a native child window (own window class, black background brush, `DefWindowProcW`). A child window can't take activation.
- `PlayerView.xaml`: `<local:VideoSurface x:Name="VideoSurface" />` instead of `vlc:VideoView`.
- `PlayerView.xaml.cs`: `_mediaPlayer.Hwnd = VideoSurface.Handle` then `Play()` — moved from the constructor to `OnLoaded` (the HWND exists only once loaded; setting it before `Play` stops libvlc opening its own window). Cleanup sets `Hwnd = IntPtr.Zero` and disposes the surface.
- `LibVLCSharp.WPF` package reference removed from the csproj.

**If touching this:** all player UI must stay in `PlayerControlsWindow` (airspace: nothing WPF can draw over the HWND). Don't reintroduce `VideoView` without dealing with its activating `ForegroundWindow`.

---

## 3. Prefetch buffer review — important bugs — `5451229`

### 3.1 Infinite hot loop if a cache file disappeared
**Symptom (latent):** CPU core at 100 %, playback frozen forever.
**Cause:** in `ReadAsync`, when reading a chunk file failed, the code assumed eviction and looped — but if the file was deleted externally (temp cleaner, antivirus, disk error, or **another app instance's `CleanupStale`**) `_chunkFiles[chunk]` still held the path, so it retried immediately forever.
**Change:** on read failure, if the index still holds that same path, remove it (`_chunkFiles[chunk] = null`, `_cachedCount--`, pulse) so the chunk is re-downloaded; logs `cache chunk N missing from disk, fetching it again`.
Also: each session holds `.session.lock` open exclusively (`FileShare.None`, `DeleteOnClose`); `CleanupStale` → `IsLiveSession` skips folders whose lock is held (and lock-less folders younger than 2 min).

### 3.2 Disk work on the UI thread / under the lock
**Cause:** `Dispose` (called on the UI thread when closing the player) cancelled downloads and deleted up to ~2000 chunk files synchronously → UI freeze on close. `EvictLocked` called `File.Delete` while holding `_gate`, which the UI thread takes every 500 ms (`GetCachedRanges`, `CurrentStall`).
**Change:** `Dispose` sets a flag and does all teardown in `Task.Run` (cancel, stop listener, dispose HttpClient, close lock file, delete folder with retries). `EvictLocked(List<string> toDelete)` only collects paths; callers delete via `DeleteFiles` after releasing the lock.

### 3.3 No low-water mark → a new connection per 2 MB
**Cause:** once the 512 MB window was full, every 2 MB of playback triggered a new open-ended `bytes=N-` request that downloaded one chunk and was abandoned mid-stream (connection torn down, in-flight bytes wasted).
**Change:** hysteresis in `FetchLoopAsync` (`_idle`, `_refillChunks`): when idle, don't start until the first missing chunk is within `readAhead - refill` of VLC's position; gaps near the position (seeks, lost chunks) start immediately. Requests are **bounded** (`RunEndLocked`: the run of missing chunks within the window), so a completed run reads the response to the end and the connection is reused. Requests ask for HTTP/2 (`RequestVersionOrLower`).

### 3.4 Seeks waited up to 20 s on a stalled connection
**Cause:** the "VLC jumped elsewhere" check only ran after `body.ReadAsync` returned data.
**Change:** each run has its own CTS in `_runCts`, its current chunk in `_runChunk`. `SetFocus`, when VLC's position moves to a different chunk and the needed chunk (`NextMissingChunkLocked`) isn't `_runChunk`, sets `_runJumped` and cancels the run **outside the lock** (`ThreadPool.QueueUserWorkItem`). Cancellation due to a jump is not an error (no backoff, no "reconnecting"); timeouts are distinguished via `RunJumped()` in the catch filters.

### 3.5 Disk full → re-download forever
**Cause:** a write failure was treated as a network error → download 2 MB, fail, back off, repeat; partial files left behind.
**Change:** `IsDiskFull` (HRESULT 0x80070070 / 0x80070027) → delete the partial file, `ShrinkForFullDisk()`: cap = cached − 8 chunks, read-ahead strictly decreases, evict; below `MinReadAheadBytes` throw `FatalStreamException` → proxy fails → `PlayerView.Reconnect` falls back to direct streaming.

### 3.6 Follow-ups found in the logs — `311716a`
- **False "jump" while a chunk was being written to disk:** at startup/after a seek VLC reads right behind the download; it consumed the finished chunk from memory and moved to the next chunk while the file was still being written, and `_runChunk` still pointed at the old chunk → §3.4 cancelled the run → ~70 one-chunk requests in a row, each paying connection latency, while the buffer was emptiest. **Fix:** `_runChunk = chunk + 1` as soon as the chunk is fully received (before the disk write).
- **Tiny top-up after every refill:** the window end moves during a ~15 s refill, so the last 1–2 chunks were fetched immediately in a separate request. **Fix:** `_idle = true` after every successful run (the hysteresis still lets near-position gaps through).

---

## 4. Download logging — `311716a`

`DownloadRunAsync` → `LogRun` writes one line per run to `stream.log`:

```
download chunks 773-805 (66.0 MB asked, at 1.51 GB of 3.84 GB, 448.0 MB already buffered ahead): saved 33 chunks, received 66.0 MB in 15.8s (4.2 MB/s) - complete
```

End reasons: `complete`, `stopped early (VLC moved elsewhere)`, `abandoned mid-chunk (VLC moved elsewhere)`, `interrupted (VLC jumped elsewhere)`, `disk full, cache shrunk`, `cancelled (player closed)`, `failed (see next line)` (followed by `download error (attempt N): ...`).

**What healthy looks like:**
1. Start: a few short `interrupted` runs at chunk 0 and one `complete` run for the last chunk — that's VLC reading the header and the index at the end of the file, then jumping to the resume position. Normal.
2. One long run filling to 512 MB at full speed (`complete`).
3. Steady state: one ~64–66 MB run every N minutes (N = 64 MB of playback time), each starting at ~448 MB already buffered ahead, **no** 2–4 MB top-ups after them.
4. **Unhealthy:** long sequences of `saved 1 chunks ... interrupted` (regression of §3.6), refills every few seconds of 2 MB (regression of §3.3).

Other `stream.log` lines: `cache chunk N missing from disk...` (§3.1), `disk full: cache shrunk to...` (§3.5), `giving up: ...` (proxy failed → direct streaming), `... signed in again, retrying with a fresh stream URL` (§5.2), `playback stalled at ... / data flowing again - resuming playback` (§6).

---

## 5. Small bugs — `9fcf2ec`

### 5.1 "Connection lost - reconnecting..." stuck after recovery
`NetworkState` returned to `Ok` only when a whole run finished (could be minutes). Now set on the **first byte** of a run (`DownloadRunCoreAsync`, `if (!gotData.Value)`).

### 5.2 Expired login token ended playback
The stream URL carries the JWT (`?token=`), built once. A 401/403 was fatal. Now:
- `StreamCacheProxy.StartAsync(originUrl, renewUrl, ct)`; `_originUrl` is mutable (volatile).
- 401/403 → `AuthRejectedException` → `FetchLoopAsync` calls `renewUrl` **once** (`renewedLogin` flag, reset after a run that got data); a second refusal → give up as before.
- `MainWindow.RenewStreamUrlAsync`: `MeAsync()`; if the session expired, `LoginAsync` with `CredentialStore.Load()` (only if "remember me" was used and the server matches), then `BuildStreamUrl`. Runs on a background thread.
- `PlayerView` takes `Func<string> originUrl` (built fresh on each direct-streaming reconnect, so it uses the current token).

### 5.3 File replaced on the server mid-playback
Probe stores `_etag` and `_lastModified`; `EnsureSameFile` checks every run's response (ETag, Last-Modified, Content-Range total length). Mismatch → `FatalStreamException("The file was changed on the server during playback.")` → direct streaming. Depends on the server sending validators; otherwise only a size change is caught. (`If-Range` was deliberately not used: a changed file would answer 200 with the full body, which the retry loop would treat as a transient error forever.)

### 5.4 Chunk file reopened for every 256 KB read
`ChunkFileReader` (one per VLC request in `ServeRangeAsync`) keeps the current chunk's `FileStream` open between reads. Safe because chunk file names are never reused (`{chunk}_{generation}.bin`) and files are opened with `FileShare.Delete`, so eviction can still delete them.

---

## 6. Bright / garbled video for ~2 s after a connection drop — `2c89976`

**Symptom:** after restoring the network, video resumed but was smeared and over-bright for ~2 s, then normal.

**Cause (from `vlc.log`):** `picture is too late to be displayed (missing 19777 ms)` and `ES_OUT_SET_(GROUP_)PCR is called too late`. While VLC's input was blocked waiting on the proxy, **VLC's playback clock kept running**. When data returned, every frame was ~20 s late; the decoder dropped reference frames to catch up → artifacts until the next keyframe.

**Change (`PlayerControlsWindow.UpdateBuffered` and helpers):**
- `stuck` (picture not advancing >1 s, playing, proxy stall >1.5 s) → **stall hold**: `_stallHold = true`, `_resyncAtMs = _pendingSeekMs ?? _lastSeenTime`, `SetPause(true)`. (VLC applies the pause as soon as its blocked read returns.) Indicator stays up during the hold.
- When `proxy.CurrentStall` has been null for `StallResumeCushion` (2 s): `ResumeAfterStall()` → `SeekTo(_resyncAtMs)` (seek = clean restart from a keyframe) and `SetPause(false)`; `_lastTimeAdvance` reset so it doesn't re-trigger.
- `OnPaused` ignores the pause while `_stallHold` (it's not a user pause). User pause during a hold → ordinary pause (no auto-resume); user resume later still resyncs. User seeks clear `_resyncAtMs`. `OnPlaybackRestarting` (reconnect) resets the hold.

**Verified** in a real test: no artifacts; log showed hold at the freeze point and a clean resume. VLC logs `prefetch: reading while paused (buggy demux?)` at that moment — harmless, expected.

**Known gap:** resume came ~9 s after the network returned instead of ~2 s. Likely VLC reconnecting to the proxy when the pause took effect (the run was interrupted right after data arrived), delaying the moment `CurrentStall` cleared. Not investigated further; needs extra logging around `_stallSince`/request ids to confirm.

---

## 7. Other notes / known items

- `vlc.log` shows `failed to create audio output` / `module not functional` at every start (pre-existing, before all of this). Audio works; likely the first audio-output attempt failing and VLC falling back. Not investigated.
- Read-ahead is byte-based (512 MB), not time-based: over an hour at 1 Mbps, ~80 s at 50 Mbps 4K.
- No ABR: single progressive file. (The old bandwidth competitor, the client-side `MediaInfoService`, is gone: thumbnails now come from the server as small JPEGs, see `library-thumbnails.md`.)
- If the proxy can't start (no Range support, server unreachable, <256 MB free disk), playback streams the origin URL directly (`MainWindow.StartProxyAsync` returns null); the buffered bar then uses an estimate (`UpdateBufferedEstimate`).
- None of the proxy code has automated tests; verification so far is manual (logs above).
