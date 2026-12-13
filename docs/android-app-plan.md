# Link Cloud Player for Android — project plan

> **Moved:** the up-to-date plan and progress now live in the Android repo,
> `D:\react\link-cloud-android\PLAN.md`. This copy is frozen as of 2026-12-13 (Phase 0 done).

Status: **Phase 0 done** · Phase 1 next · Created 2026-12-13 · Updated 2026-12-13

Project: `D:\react\link-cloud-android` (package `com.linkcloud.player`).

## Progress

| Phase | Status | Done |
|---|---|---|
| 0 — Setup and spike | ✅ Done | 6 / 6 |
| 1 — Login and library | ⬜ Not started | 0 / 3 |
| 2 — Player core | ⬜ Not started | 0 / 5 |
| 3 — Prefetch buffer | ⬜ Not started | 0 / 4 |
| 4 — Background, PiP, media session | ⬜ Not started | 0 / 3 |
| 5 — Library actions and live updates | ⬜ Not started | 0 / 5 |
| 6 — Downloads and offline | ⬜ Not started | 0 / 2 |
| 7 — Polish and release | ⬜ Not started | 0 / 5 |
| **Overall** | | **6 / 33 (~18 %)** |

Versions in use (checked 2026-12-13): AGP 9.4.1, Gradle 9.6.0, Kotlin **2.4.21**
(2.5.0 not usable yet: Hilt 2.61 can't read its metadata), KSP 2.3.15, Hilt 2.61,
Compose BOM 2026.12.00 (needs compileSdk **37.1**), Navigation 2.10.2, OkHttp 5.5.1,
kotlinx-serialization 1.13.0, coroutines 1.11.0, **LibVLC 3.7.8** (4.0 is still EAP).

A native Android app that does what the Windows app (`LinkCloudPlayer`) does:
sign in to the existing link-cloud server, browse the library, and play any
video file with full controls, through the same kind of local prefetch
buffer (`StreamCacheProxy`). It reuses the server as it is: **no backend
changes are needed**.

Read alongside:
- `PLAN.md` — why the app embeds VLC instead of a platform player.
- `docs/feature-roadmap.md` — server endpoints, data model, decisions (all still apply).
- `docs/stream-cache-and-playback-fixes.md` — how the prefetch buffer works and every bug already fixed in it. **The Android port must keep the same behaviour and invariants.**
- `docs/library-thumbnails.md`, `docs/seek-preview-thumbnails.md` — thumbnails and seek-bar previews.

---

## 1. Goals and scope

### Must have (v1)
1. Sign in (server URL + email + password), remembered securely.
2. Library: Continue Watching, My List, My Library grid, search, server thumbnails.
3. Player that plays **every format the Windows app plays** (MKV/MP4/AVI/MOV/WebM/TS, H.264/HEVC/VP9/AV1, AAC/AC3/E-AC3/DTS/FLAC/Opus, embedded + external subtitles, multiple audio tracks).
4. **Prefetch buffer** identical in design to `StreamCacheProxy` (disk chunk cache, read-ahead, refill hysteresis, stall hold, reconnect, token renewal).
5. Watch progress synced with the server (resume on any device), with an offline queue.
6. Phone-friendly player: gestures, rotation, Picture-in-Picture, background audio, lock-screen / Bluetooth controls.

### Should have (v1.x)
- Card actions: details, mark watched, My List, rename, trash/restore, share links (Android share sheet).
- Live updates (SSE) while the app is open.
- Seek-bar preview thumbnails (storyboards).
- Downloads to the device and offline playback.

### Later
- Playlists / collections, TV-show grouping (roadmap Phases 3–4, once built on Windows/server).
- Android TV / tablet layouts, Chromecast (hard with VLC; see section 13).

### Not in scope
- Uploading, "Add from URL" jobs, admin features.

---

## 2. Tech stack

| Area | Choice | Why |
|---|---|---|
| Language | **Kotlin** | Native, coroutines. |
| UI | **Jetpack Compose** + Material 3 (dark theme) | Modern, matches the Windows app's dark look. |
| Navigation | Navigation Compose (type-safe routes) | Standard. |
| DI | **Hilt** | One shared `ApiClient`, `LibraryRepository`, `ProgressSync`, `PlayerEngine`, etc. |
| Player engine | **LibVLC for Android** (`org.videolan.android:libvlc-all`, latest **3.x stable**; avoid 4.0 EAP builds) | Same engine as Windows; plays everything. |
| Media session / notification | **androidx.media3-session** with a small `SimpleBasePlayer` adapter around LibVLC | Lock screen, notification, Bluetooth/headset buttons, Android Auto-style controllers, all for free. |
| HTTP | **OkHttp** (+ Retrofit with kotlinx-serialization converter for the JSON API) | HTTP/2, connection reuse, interceptors for auth. |
| SSE | `okhttp-sse` | Live events (`/api/jobs/events`). |
| JSON | kotlinx.serialization | Fast, no reflection. |
| Images | **Coil 3** (memory + disk cache) | Thumbnails, keyed like Windows (`?v=<thumb_generated_at>`). |
| Local storage | **Room** (library snapshot, pending progress queue, downloads), **DataStore** (settings) | Survives process death; offline start. |
| Secrets | Android Keystore + Tink-encrypted DataStore (or AndroidX Security-Crypto if still preferred) | Replaces Windows DPAPI `CredentialStore`. |
| Background work | Foreground service (playback), **WorkManager** (progress flush, downloads) | Android's rules for background work. |
| Logging | Own file logger (port of `AppLog`: size cap, token redaction) + "Share logs" in Settings | Same `stream.log` / `vlc.log` for debugging. |
| Tests | JUnit, kotlinx-coroutines-test, **OkHttp MockWebServer** (proxy tests), Compose UI tests | The proxy gets automated tests this time. |

Build settings: `minSdk 26` (Android 8.0: PiP, AAudio, adaptive icons), `targetSdk` = latest,
App Bundle with per-ABI splits (LibVLC is ~20–30 MB per ABI; ship `arm64-v8a`,
`armeabi-v7a`, and `x86_64` for the emulator).

Repository: a **new repo** `link-cloud-android` (e.g. `D:\react\link-cloud-android`), not inside this one.

---

## 3. Backend integration (no changes)

Everything the Windows app uses works the same:

| Endpoint | Android use |
|---|---|
| `POST /api/auth/login`, `GET /api/auth/me` | Login; cookie JWT kept in a persistent OkHttp `CookieJar`. |
| `GET /api/files?include=state`, `?ids=` | Library + live-update catch-up. |
| `GET /api/files/:id/stream?token=` | Origin for the prefetch proxy (or for VLC directly as a fallback). |
| `PUT`/`PATCH /api/files/:id/state` | Progress, watched, favourite (last-write-wins with `client_updated_at`). |
| `GET /api/files/:id/thumbnail?v=` | Library thumbnails. |
| `GET /api/files/:id/storyboard[/n.jpg]` | Seek-bar previews. |
| `GET /api/jobs/events` (SSE) | Live library updates while the app is open. |
| `PATCH/DELETE /api/files/:id`, trash, bulk, restore | Card actions. |
| `POST /api/files/:id/share`, `/api/shares` | Share links → Android share sheet. |
| `GET /api/files/:id/download` (Range) | Downloads with resume. |

Auth details to copy from Windows:
- The token is read from the cookie jar (`GetAuthToken`) and put on the stream URL (`BuildStreamUrl`). That URL **stays inside the app** (never shared or logged; the logger redacts `token=`).
- On 401: log in again once with the saved credentials (`RenewStreamUrlAsync` / `ProgressSync` behaviour), then retry.

---

## 4. Architecture

```
┌──────────────────────────── UI (Compose) ────────────────────────────┐
│ LoginScreen  HomeScreen  SearchScreen  DetailsSheet  TrashScreen     │
│ DownloadsScreen  SettingsScreen  PlayerScreen (+ controls overlay)   │
└───────────────┬──────────────────────────────────────┬───────────────┘
                │ ViewModels (StateFlow)               │
┌───────────────▼──────────────┐        ┌──────────────▼───────────────┐
│ Data layer                   │        │ Playback layer               │
│ ApiClient (Retrofit/OkHttp)  │        │ PlaybackService (Media3      │
│ SessionStore (Keystore)      │        │   MediaSessionService, FGS)  │
│ LibraryRepository (Room)     │        │ VlcPlayer (LibVLC wrapper)   │
│ ProgressSync (Room queue +   │        │ VlcSessionPlayer (Media3     │
│   WorkManager)               │        │   SimpleBasePlayer adapter)  │
│ LiveEvents (SSE)             │        │ StallController (stall hold) │
│ DownloadRepository           │        │ StoryboardPreview            │
│ ThumbnailLoader (Coil)       │        │ StreamCacheProxy  ◀──────────┼── VLC reads
└──────────────────────────────┘        └──────────────────────────────┘    http://127.0.0.1
```

Package layout:

```
app/src/main/java/com/linkcloud/player/
  App.kt                      Hilt application, log + cache cleanup at start, LibVLC warmup
  core/log/AppLog.kt          size-capped file logs, token redaction
  core/net/                   OkHttp client, CookieJar, auth interceptor, network monitor (metered?)
  data/api/                   ApiService (Retrofit), DTOs (FileItem, FileState, MediaInfo, Storyboard, ShareLink…)
  data/auth/                  SessionStore, AuthRepository (login, me, renew)
  data/library/               LibraryRepository, Room entities/DAO, TitleParser (port)
  data/progress/              ProgressSync, PendingStateDao, ProgressFlushWorker
  data/live/                  LiveEvents (SSE)
  data/download/              DownloadRepository, DownloadWorker
  stream/                     StreamCacheProxy, LocalHttpServer, ChunkStore, FetchLoop, StreamLog
  player/                     PlayerEngine, VlcPlayer, PlaybackService, VlcSessionPlayer,
                              StallController, StoryboardPreview, TrackSelection
  ui/theme/  ui/components/   dark theme, icons, cards, toasts (Snackbar), dialogs, bottom sheets
  ui/login/ ui/home/ ui/search/ ui/details/ ui/player/ ui/downloads/ ui/trash/ ui/settings/
```

### Windows → Android mapping

| Windows file | Android counterpart | Notes |
|---|---|---|
| `Services/ApiClient.cs` | `data/api/ApiService.kt` + `ApiClient.kt` | Same endpoints, same error envelope (`{ error }`) → `ApiException`. |
| `Services/CredentialStore.cs` (DPAPI) | `data/auth/SessionStore.kt` (Keystore) | Server URL, email, password (encrypted). |
| `Services/LibraryStore.cs` | `data/library/LibraryRepository.kt` | Exposes `StateFlow<Library>`; Room snapshot = fast start/offline. |
| `Services/ProgressSync.cs` | `data/progress/ProgressSync.kt` | Same rules (section 8). Queue in Room, not JSON. |
| `Services/LiveEvents.cs` | `data/live/LiveEvents.kt` | Only while the app is in the foreground. |
| `Services/DownloadManager.cs` | `data/download/*` | WorkManager + foreground notification. |
| `Services/ThumbnailCache.cs` | Coil disk cache | Cache key includes `thumb_generated_at`. |
| `Services/StoryboardService.cs`, `StoryboardPreview.cs` | `player/StoryboardPreview.kt` | Manifest + sprite sheets, `IndexAt`, `TileRect`. |
| `Services/PlayerEngine.cs` | `player/PlayerEngine.kt` | One shared `LibVLC`, created off the main thread at startup. |
| `Services/StreamCacheProxy.cs` | `stream/StreamCacheProxy.kt` (+ helpers) | Line-by-line port, section 6. |
| `Services/AppLog.cs` | `core/log/AppLog.kt` | `stream.log`, `vlc.log`, `app.log`. |
| `Services/AppSettings.cs` | DataStore `Settings` | Volume/mute not needed (system volume), add cache size, mobile-data rules. |
| `Views/PlayerView.xaml.cs` | `ui/player/PlayerScreen.kt` + `player/VlcPlayer.kt` | Reconnect logic, progress saving, fullscreen = orientation. |
| `Views/PlayerControlsWindow.xaml.cs` | `ui/player/PlayerControls.kt` + `player/StallController.kt` | Controls, seek bar with cached ranges, stall hold. |
| `Views/VideoSurface.cs` | `VLCVideoLayout` in `AndroidView` | No airspace problem: Compose can draw over it. |
| `Views/LibraryView*.cs` | `ui/home/*`, `ui/search/*` | Long-press = context menu (bottom sheet). |
| `Views/Panels/*` | Bottom sheets / screens | Details, Downloads, Trash. |
| `Models/TitleParser.cs` | `data/library/TitleParser.kt` | Port as is; add unit tests. |

---

## 5. Player

### 5.1 LibVLC setup (`PlayerEngine`)
- Create **one** `LibVLC` instance at app start on `Dispatchers.Default` (same reasoning as Windows: plugin loading is slow). The player screen waits on it.
- Options (start with these, tune with real files):
  - `--no-video-title-show`
  - hardware decoding **on**: `media.setHWDecoderEnabled(true, false)` (falls back to software if MediaCodec can't handle the stream). *Different from Windows on purpose:* phones can't software-decode 4K HEVC smoothly and it drains the battery.
  - audio output: default (`AudioTrack`) first; test `opensles`/`aaudio` if there are start-up or resume gaps (see 5.6).
  - `:network-caching=1000` per media (same as Windows: the real buffer is the proxy).
  - `:start-time=<s>` for resume, external subtitles via `media.addSlave(...)`.
- Forward LibVLC log messages at Warning+ to `vlc.log` (same as Windows).
- Setting: "Hardware decoding: Auto / Off" for the rare device or file where MediaCodec misbehaves; on a decoder error, retry that file once with software decoding.

### 5.2 Video surface
- `org.videolan.libvlc.util.VLCVideoLayout` inside Compose `AndroidView`; `mediaPlayer.attachViews(layout, null, /*subtitles*/ true, /*textureView*/ false)`.
- Detach on dispose; re-attach after PiP / rotation without recreating the player.
- Aspect / zoom: Fit, Fill (crop), 16:9, 4:3, Original — `mediaPlayer.videoScale` / `aspectRatio`. Pinch to zoom toggles Fit ↔ Fill.

### 5.3 Controls (Compose overlay)
Same set as Windows, adapted for touch:
- Top bar: back, title, audio & subtitles, speed, aspect, lock-controls, PiP.
- Centre: play/pause, ±10 s.
- Bottom: seek bar with **cached ranges from the proxy** (`getCachedRanges()`, byte→time mapping via time anchors, like `PlayerControlsWindow`), current / remaining time (tap to toggle), storyboard preview above the thumb while dragging.
- Gestures: tap = show/hide; **double-tap left/right = −10/+10 s** (stacking: +20, +30…); horizontal drag = scrub; vertical drag right half = volume, left half = brightness; pinch = zoom; long-press = 2× speed while held.
- Auto-hide after 3 s while playing; always visible when paused.
- Indicators: "Loading…", "Buffering… 4.5 MB/s", "Connection lost – reconnecting…", errors with Retry.
- Keep the screen on while playing (`FLAG_KEEP_SCREEN_ON`).
- Orientation: start in landscape (sensor-landscape); a button to rotate/lock. Immersive mode (hide system bars) while the player is open.

### 5.4 Tracks and subtitles
- Audio and subtitle pickers (bottom sheet) from `mediaPlayer.audioTracks` / `spuTracks`, "Off" for subtitles.
- External subtitles: Storage Access Framework picker (`.srt/.ass/.vtt`) → copy to app cache → `addSlave`.
- Subtitle size/colour/background options (LibVLC `--freetype-*` options or `--sub-text-scale`).
- Subtitle delay and audio delay (±50 ms steps) — handy on Bluetooth headphones (they add latency).
- Re-apply chosen tracks and speed after a reconnect (port `ReapplyTracksWhenReady`).

### 5.5 Reconnect logic (port of `PlayerView`)
- `EncounteredError` → up to N reconnects with growing delay, reopening a new `Media` at the last known time; reset the budget after 15 s of good playback.
- If the proxy has failed (`isFailed`), dispose it and fall back to direct streaming of the origin URL (fresh token each time).

### 5.6 Lessons from the Windows app (build them in from day one)
- **Audio missing for ~1.5 s after resuming a long pause.** On Windows, `vlc.log` showed `playback way too late: flushing buffers` then `way too early: playing silence`: the audio device wakes up late and VLC resyncs. Bluetooth headphones make it worse, and phones use them a lot. Fix in the player from the start: if the pause lasted more than ~30 s (or the audio route changed meanwhile), **resume with a seek to the current position**. That restarts audio and video together cleanly (the same trick the stall hold uses). Log the case so it can be checked.
- **Smeared, over-bright picture after a network stall.** Port the stall hold exactly (section 6.6).
- **Native crashes can't be caught.** Keep all LibVLC calls on one thread or guarded by a "released" flag (Windows `_closed`). Never touch the player after `release()`; unsubscribe events first.
- Never do disk or network work on the main thread (Windows UI freezes in `Dispose`).

### 5.7 Background, PiP, media session
- `PlaybackService` = Media3 `MediaSessionService` with `foregroundServiceType="mediaPlayback"`. It **owns** the `VlcPlayer`, so playback survives the screen being rotated or the activity going away.
- `VlcSessionPlayer extends SimpleBasePlayer`: maps play/pause/seek/position/duration/metadata (title + thumbnail) to LibVLC. That gives the media notification, lock screen controls, and headset/Bluetooth buttons.
- **Picture-in-Picture**: `setAutoEnterEnabled(true)` (API 31+) or enter on `onUserLeaveHint`; aspect ratio from the video size; PiP actions: play/pause, ±10 s.
- **Background audio** (screen off / app left without PiP): a setting, default **pause** when leaving the app, with an option to keep playing audio.
- **Audio focus**: pause on a phone call or another app's audio; duck for notifications. **Pause when headphones are unplugged** (`ACTION_AUDIO_BECOMING_NOISY`).
- Process death: progress is saved every 5 s locally, so reopening resumes where it stopped.

---

## 6. Stream cache proxy (port of `StreamCacheProxy`)

### 6.1 Design (unchanged)
```
VLC ──HTTP Range──▶ LocalHttpServer (ServerSocket on 127.0.0.1:0, secret path)
                         │ serve from: chunk file on disk / live chunk in memory / wait for it
FetchLoop ──Range requests (OkHttp, HTTP/2)──▶ origin /api/files/:id/stream?token=
                         │ writes 2 MB chunk files
                         ▼
             <cacheDir>/stream-cache/<session-uuid>/{chunk}_{generation}.bin
```

### 6.2 Kotlin structure
| Piece | Responsibility |
|---|---|
| `StreamCacheProxy` | Public API: `start(originUrl, renewUrl)`, `url`, `getCachedRanges()`, `bytesDownloaded`, `currentStall`, `networkState`, `newestRequest`, `isFailed`, `close()`. Holds the state under one lock. |
| `LocalHttpServer` | `ServerSocket(0, 50, InetAddress.getByName("127.0.0.1"))`; one coroutine per connection on `Dispatchers.IO`; parses `GET`/`HEAD` + `Range`, writes `206`/`200`/`416` headers; checks the secret path. |
| `ChunkStore` | Chunk index (`Array<String?>`), generations, LRU eviction outside the protected window, `ChunkFileReader` (keeps the current `RandomAccessFile` open between reads), stale-session cleanup. |
| `FetchLoop` | Download runs, high/low water marks, jump detection, stall timeout, backoff, auth renewal, file-changed check, disk-full shrink. |
| `StreamLog` | One line per run, same format as Windows (`download chunks 773-805 (66.0 MB asked, …) - complete`). |

### 6.3 Behaviour to keep (from `stream-cache-and-playback-fixes.md`)
- [ ] Bounded runs over the missing chunks in the window; read each response to the end so the connection is reused (§3.3).
- [ ] **High-water** read-ahead, **low-water** refill gap (read-ahead / 8); `idle = true` after every successful run; gaps near the position start immediately (§3.3, §3.6).
- [ ] Per-run cancellation when VLC jumps to another chunk; cancel **outside** the lock; a jump is not an error (§3.4).
- [ ] `runChunk = chunk + 1` as soon as a chunk is fully received, before writing it to disk (§3.6).
- [ ] Missing chunk file on read → drop it from the index and fetch again (no hot loop) (§3.1).
- [ ] Disk full → delete the partial file, shrink the cache cap and read-ahead, give up below the minimum → direct streaming (§3.5).
- [ ] Stall timeout 20 s → retry with backoff 1, 2, 4 … 10 s, forever; `networkState` back to Ok on the **first byte** (§5.1).
- [ ] 401/403 → renew the URL once, then give up (§5.2).
- [ ] ETag / Last-Modified / total length check on every run → "file changed on the server" → direct streaming (§5.3).
- [ ] Chunk file names never reused (`{chunk}_{generation}.bin`), so readers can keep files open while eviction deletes them (§5.4). On Android, deleting an open file is fine (POSIX).
- [ ] No disk I/O or network calls while holding the lock; close/teardown on a background thread (§3.2).
- [ ] Session lock: `FileChannel.tryLock()` on `.session.lock`; cleanup of stale sessions skips locked folders and folders younger than 2 min (§3.1).

Threading: use a plain `ReentrantLock`/`synchronized` for the shared state (short critical sections, like `_gate`), and a "changed" signal that never resumes waiters inline (a `MutableStateFlow<Long>` version counter, or a `CompletableDeferred` swapped under the lock and completed after releasing it). Readers `await` the signal with a timeout.

### 6.4 Android-specific numbers and rules
| Setting | Windows | Android default | Notes |
|---|---|---|---|
| Chunk size | 2 MB | 2 MB | Same. |
| Read-ahead (high water) | 512 MB | **256 MB on Wi-Fi**, **64 MB on mobile data** | Setting: "Prefetch on mobile data: Off / Small / Full". Switch live when the network changes (`ConnectivityManager` callback, `isActiveNetworkMetered`). |
| Refill gap (low water) | read-ahead / 8 | read-ahead / 8 | Same. |
| Cache cap | 4 GB, ≤ ¼ of free space | **1 GB**, ≤ ¼ of allocatable space | `StorageManager.getAllocatableBytes`. Setting: 512 MB – 4 GB. |
| Minimum free space | 256 MB | 256 MB | Below → direct streaming. |
| Cache folder | `%TEMP%` | `context.cacheDir/stream-cache` | Android may clear it under low storage: the "missing chunk" handling covers that. |
| Stall timeout | 20 s | 20 s | Same. |

Also:
- On a **metered** network with prefetch Off, the proxy still runs (smooth seeking, reconnect), but only keeps a small window ahead (32 MB).
- Doze / screen off: while playback runs in the foreground service, the network stays available. When paused for a long time, stop fetching once the window is full (already the case) and let the service drop to non-foreground after a few minutes paused.
- Wi-Fi ↔ mobile switch: the run fails or stalls → normal retry. Use `network.bindSocket`-free default routing; OkHttp picks the new network on reconnect.
- Cleartext: VLC talks to `127.0.0.1` over plain HTTP. LibVLC uses native sockets (not affected by Android's cleartext policy), but add a `network_security_config` that allows cleartext **only** for `127.0.0.1`, so any Java-side check (and future players) work too.

### 6.5 Logs
Same `stream.log` lines as Windows (download runs, errors, stall hold, giving up, cache chunk missing, disk full, signed in again). Settings → "Share logs" zips `stream.log`, `vlc.log`, `app.log` (tokens already redacted) and opens the share sheet.

### 6.6 Stall hold (port of `UpdateBuffered` + `ResumeAfterStall`)
Every 500 ms while the player screen is active:
- `stuck` = revealed && state Playing/Buffering && `proxy.currentStall > 1.5 s` && time hasn't advanced for > 1 s.
- On `stuck`: `stallHold = true`, `resyncAt = pendingSeek ?: lastSeenTime (or startMs)`, pause, log.
- While held: once `currentStall == null` for 2 s → seek to `resyncAt`, play, log.
- A user pause during a hold becomes an ordinary pause; the next play still resyncs. User seeks clear `resyncAt`. A reconnect resets the hold.
- `Paused` events during a hold are ignored by the UI (not a user pause).

### 6.7 Tests (new — Windows has none)
With `MockWebServer` serving a generated file with Range support:
- sequential read matches the origin byte for byte;
- seek far ahead → run cancelled, new run at the target, no error/backoff;
- stall (server throttled to 0) → `currentStall` set after the timeout, retry, recovery;
- 401 once → renew called once and the run retried; 401 twice → failed;
- ETag change → fatal → `isFailed`;
- disk full (fake `ChunkStore` throwing ENOSPC) → shrink, then give up below the minimum;
- chunk file deleted underneath → refetched;
- refill hysteresis: no request until the gap reaches the refill size.

---

## 7. Library

- **Login screen**: server URL, email, password, "Remember me". On start: `GET /api/auth/me`; if expired and remembered → log in silently.
- **Home** (vertical list of rows, like Windows):
  - Hero (most recent Continue Watching item) with Resume / Play.
  - Continue Watching (progress bar, long-press → Remove).
  - My List (favourites).
  - My Library: grid (2 columns on phones, adaptive on tablets) with poster thumbnails, title (from `display_name` / `TitleParser`), duration, watched tick.
- **Search**: top app bar search, matches display name and original name (later: languages).
- **Sort**: Recently added · Name · Size · Last watched.
- **Pull to refresh**; startup shows the Room snapshot immediately, then refreshes.
- **Resume prompt**: tapping a file with progress shows "Resume from 42:10" / "Start over" (bottom sheet), same as Windows.
- **Card actions** (long-press → bottom sheet): Play · Play from beginning · Add to / Remove from My List · Mark watched/unwatched · Share link › (24 h / 7 d / 30 d, allow download) · Download · Details · Rename · Delete (→ Trash, Snackbar with Undo).
- **Multi-select**: long-press enters selection mode; top bar shows *N selected* with Download · Delete · My List · Select all.
- **Details** (bottom sheet / screen): thumbnail, names, size, date, duration, resolution, codecs, audio/subtitle languages (`media_info`), active share links with Revoke.
- **Trash** screen: restore, delete permanently, empty, days left.
- **Live updates**: `LiveEvents` connected while any screen is visible (stop in `onStop`, reconnect + catch up in `onStart`); `LibraryChanged` → `GET /api/files?ids=…`.

---

## 8. Watch progress (port of `ProgressSync`)

Same rules as Windows so devices agree:
- While playing, record the position locally every **5 s**; send `PUT /state` at most every **15 s**, and immediately on pause, seek, end, leaving the player, and the app going to the background.
- Positions under **30 s** are not saved (protects "Play from beginning").
- Past **95 %** the server marks it watched and resets the position.
- Every change goes through the **offline queue** (Room table `pending_state`, per server + user): applied locally at once, sent in order, newest change per file wins, retried every 30 s while failing, plus a `ProgressFlushWorker` (WorkManager, network-connected constraint) so a change made just before the app is killed still reaches the server.
- Server answer (last-write-wins on `client_updated_at`) replaces the local state unless a newer local change is pending (same merge as `ProgressSync` lines ~330–360).
- 401 → silent re-login once.

---

## 9. Downloads and offline playback

- "Download" → `DownloadWorker` (WorkManager, long-running with a foreground notification showing progress; cancel action).
- Saved to app-specific external storage (`getExternalFilesDir(Movies)`) by default — no storage permission needed. Option to export to the shared Movies folder via MediaStore.
- Resume after interruption with HTTP Range (`<name>.<id>.part`, like `.lcpart`).
- Rules: Wi-Fi only by default (setting), check free space before starting.
- Downloads screen: progress, speed, pause/cancel/retry, delete.
- **Offline playback**: when a file is downloaded, the player opens the local file directly (no proxy); progress is queued and synced later. The library shows a "downloaded" badge and a Downloads filter that works offline.

---

## 10. Settings

- Account: server URL, signed-in user, Sign out (clears cookies, session, Room snapshot, caches).
- Playback: hardware decoding (Auto/Off), default speed, resume behaviour (ask / always resume), background playback (pause / keep playing audio), auto PiP on/off, double-tap seek length (5/10/15 s), default subtitle language / audio language.
- Streaming: prefetch on mobile data (Off/Small/Full), cache size, "Clear stream cache".
- Downloads: Wi-Fi only, location.
- Subtitles: size, colour, background.
- About / Share logs / version.

---

## 11. Manifest and permissions

```xml
<uses-permission android:name="android.permission.INTERNET" />
<uses-permission android:name="android.permission.ACCESS_NETWORK_STATE" />
<uses-permission android:name="android.permission.FOREGROUND_SERVICE" />
<uses-permission android:name="android.permission.FOREGROUND_SERVICE_MEDIA_PLAYBACK" />
<uses-permission android:name="android.permission.FOREGROUND_SERVICE_DATA_SYNC" />  <!-- downloads -->
<uses-permission android:name="android.permission.POST_NOTIFICATIONS" />          <!-- Android 13+, asked when first needed -->
<uses-permission android:name="android.permission.WAKE_LOCK" />

<application android:networkSecurityConfig="@xml/network_security_config" ...>
  <activity android:name=".MainActivity"
      android:supportsPictureInPicture="true"
      android:configChanges="orientation|screenSize|screenLayout|smallestScreenSize|keyboardHidden"
      android:resizeableActivity="true" />
  <service android:name=".player.PlaybackService"
      android:foregroundServiceType="mediaPlayback" android:exported="true">
    <intent-filter><action android:name="androidx.media3.session.MediaSessionService" /></intent-filter>
  </service>
</application>
```

`network_security_config.xml`: HTTPS everywhere; cleartext allowed only for `127.0.0.1`
(and for the server's host only if the user's server URL is `http://`, e.g. a LAN test server).

Optional: an intent filter so a share link (`/api/s/<token>`) or a local video file can be opened in the app.

---

## 12. Phases

Each phase ends with a working app.

### Phase 0 — Project setup and spike (2–3 days)
- [x] New repo, Gradle (version catalog), Hilt, Compose, Navigation, Material 3 dark theme, `AppLog`.
- [x] Manifest: `LinkCloudApp`, network security config (HTTPS only, cleartext only for `127.0.0.1`), `configChanges` so rotation doesn't restart the video.
- [x] LibVLC dependency + `PlayerEngine` (one shared `LibVLC`, warmed up at app start).
- [x] Test flow instead of a hard-coded URL: a bare login → file list (search, HW decode switch) → player (`ui/spike/`). Player: `VLCVideoLayout`, play/pause, ±10 s, double-tap seek, seek bar, audio and subtitle track menus, speed, aspect ratio, HW/SW switch, codec info overlay, landscape + immersive, pause on leaving the app.
- [x] Check on a real phone with the test set (section 14): MKV + AC3/DTS, HEVC 10-bit, 4K, multi-audio, embedded ASS subtitles, AVI. *(2026-12-13: every file plays with sound.)*
- [x] Decide hardware decoding defaults and audio output from the results. *Decision: hardware decoding **on** by default (LibVLC falls back to software per file); LibVLC's default audio output. Revisit only if a device shows problems.*

**Done when:** every test file plays with sound on a real phone.

Notes from Phase 0:
- LibVLC 3.x for Android has **no log callback**, so there is no `vlc.log` like on Windows; VLC's messages go to logcat (tag `VLC`). `app.log` (in the app's files folder) records sign-in, open, errors.
- The debug APK is ~115 MB because it contains LibVLC for all 4 CPU types; per-ABI splits (Phase 7) bring a phone's download to ~25–30 MB.
- The `ui/spike/` screens are temporary: login/library are replaced in Phase 1, the player grows into the real one in Phase 2.

### Phase 1 — Login and library (4–6 days)
- [ ] `ApiClient`, persistent cookie jar, `SessionStore`, login screen, silent re-login.
- [ ] `LibraryRepository` + Room snapshot; Home with Continue Watching, My List, grid; thumbnails via Coil; search; sort; pull to refresh.
- [ ] `TitleParser` port with unit tests.

**Done when:** the library matches the Windows app's, starts instantly from the snapshot, and survives an app restart without logging in again.

### Phase 2 — Player core (6–8 days)
- [ ] `PlayerEngine` warm-up, `VlcPlayer`, player screen with controls overlay, gestures, auto-hide, immersive, orientation.
- [ ] Audio/subtitle pickers, external subtitles, speed, aspect/zoom, subtitle/audio delay.
- [ ] Resume prompt, `:start-time`, reconnect logic, error screen with Retry.
- [ ] `ProgressSync` with Room queue + WorkManager flush.
- [ ] Long-pause resume fix (5.6).

**Done when:** watch 10 minutes on the phone, open the Windows app, and it resumes at the same spot (and the other way round). No audio gap after a 5-minute pause with Bluetooth headphones.

### Phase 3 — Prefetch buffer (6–9 days)
- [ ] `StreamCacheProxy` port (section 6) + MockWebServer tests.
- [ ] Seek bar cached ranges + time anchors; buffering speed indicator.
- [ ] Stall hold; fallback to direct streaming; metered-network rules; stale cache cleanup at start.
- [ ] `stream.log` in the same format as Windows.

**Done when:** `stream.log` from a 1-hour session looks "healthy" as defined in `stream-cache-and-playback-fixes.md` §4; turning Wi-Fi off for 30 s mid-video gives a clean hold and resume with no smeared picture; seeking into a buffered range is instant.

### Phase 4 — Background, PiP, media session (3–5 days)
- [ ] `PlaybackService` (Media3 `MediaSessionService`) owning the player; `VlcSessionPlayer` adapter.
- [ ] Notification + lock screen controls with title and thumbnail; headset/Bluetooth buttons.
- [ ] PiP (auto-enter, actions), audio focus, becoming-noisy pause, background playback setting.

**Done when:** rotate, enter PiP, lock the screen, take a phone call and unplug headphones mid-video: playback behaves correctly every time and progress is never lost.

### Phase 5 — Library actions and live updates (4–6 days)
- [ ] Long-press menu, multi-select, details sheet, rename, trash + Undo, Trash screen.
- [ ] My List, mark watched/unwatched, remove from Continue Watching.
- [ ] Share links via the share sheet; revoke from details.
- [ ] `LiveEvents` (SSE) while in the foreground.
- [ ] Seek-bar storyboard previews.

**Done when:** a rename or delete on Windows shows up on the phone within a few seconds, and the other way round.

### Phase 6 — Downloads and offline (4–6 days)
- [ ] `DownloadWorker` with resume, notification, Downloads screen, Wi-Fi-only setting.
- [ ] Offline playback of downloaded files, offline progress queue, "Downloaded" filter.

**Done when:** in airplane mode a downloaded video plays, and its progress reaches the server after reconnecting.

### Phase 7 — Polish and release (3–5 days)
- [ ] Settings screen, Share logs, app icon, splash.
- [ ] Tablet layout (adaptive grid, two-pane details).
- [ ] R8/ProGuard rules (keep LibVLC JNI classes, kotlinx.serialization), App Bundle with ABI splits, release signing.
- [ ] Distribution: sideload APK / private Play Console internal testing track.
- [ ] Baseline profile for faster start.

Rough total: **5–8 weeks** of focused work for one developer.

---

## 13. Risks and open questions

| Risk / question | Plan |
|---|---|
| Some devices' hardware decoders mishandle some files (green frames, crashes). | Auto fallback to software for that file; "Hardware decoding: Off" setting; log the device + codec. |
| Software decoding of 4K HEVC is too slow on mid-range phones. | Hardware decoding by default; show a hint if frames drop heavily in software mode. Server-side transcoding is out of scope. |
| LibVLC APK size (~25 MB per ABI). | App Bundle / ABI splits. |
| LGPL (LibVLC). | Dynamic linking via the official AAR is fine; mention LibVLC + licence in About; don't modify LibVLC itself. |
| Android may clear `cacheDir` while playing. | Already handled (missing chunk → refetch). |
| Mobile data cost. | Metered-network read-ahead rules + setting (6.4). |
| Chromecast. | LibVLC has its own renderer discovery (`RendererDiscoverer`) that can cast to Chromecast, with transcoding on the phone. Treat as an experiment, after v1. |
| Android TV. | Possible later: same data/player layers, a D-pad-friendly UI (Compose for TV). |
| Battery during long sessions. | Hardware decoding, no work while paused beyond filling the window, stop SSE in the background. |
| Background restrictions on some vendors (Xiaomi, Oppo, Samsung). | Foreground service for playback and downloads; a help note on battery optimisation in Settings if downloads get killed. |

Open questions for you:
1. Background playback default: pause when leaving the app, or keep playing audio?
2. Mobile data default: prefetch Off, Small (64 MB) or Full?
3. Distribution: sideloaded APK only, or a private Play Store track?
4. Is Android TV wanted eventually (affects how the UI is structured from the start)?

---

## 14. Test plan

Test files (keep a fixed set on the server):
- MKV H.264 + AC3 5.1; MKV HEVC 10-bit + DTS; MP4 H.264 + AAC; 4K HEVC; AVI (Xvid + MP3); WebM VP9 + Opus; file with 3 audio tracks; file with ASS styled subtitles; a 5+ GB file; a short (< 1 min) file.

Devices: one recent flagship, one mid-range (3–4 GB RAM), one older Android 8/9 phone, one tablet, the emulator (x86_64) for UI.

Scenarios (manual, per release):
- Play each test file: picture, sound, tracks, subtitles.
- Seek: drag, double-tap, into buffered and unbuffered ranges.
- Network: Wi-Fi off 30 s mid-video; Wi-Fi → mobile switch; airplane mode at start; very slow network (throttled hotspot).
- Lifecycle: rotate, PiP, home button, lock screen, incoming call, Bluetooth connect/disconnect, headphones unplugged, app killed from recents mid-video (resume point kept).
- Long pause (5+ min) then resume: no missing audio.
- Sync: progress, watched, My List, rename, trash between phone and Windows app.
- Token expiry: let the session expire mid-playback (or revoke it) → silent re-login, playback continues.
- Storage: nearly full device → proxy shrinks then falls back to direct streaming without crashing.

Automated: proxy tests (6.7), `TitleParser` tests, `ProgressSync` merge tests, a few Compose UI tests for login and library.
