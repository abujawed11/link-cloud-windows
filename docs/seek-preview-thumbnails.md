# Seek-bar preview thumbnails ("storyboards")

**Status:** implemented 2026-12-02 (backend, Windows app, web frontend); not yet deployed (see §11)
**Touches:** `link-cloud/backend` (generate, track, serve), `link-cloud/frontend`
(status, generate buttons, hover preview) and `LinkCloudPlayer` (same)
**Backend branch:** build on `feature` (it has migrations 004–005). The local
`link-cloud` checkout is on `multi-download`, which is behind.

Hovering the player's seek bar shows a small frame from that point in the
video, like YouTube/Netflix. The server makes these "storyboards" once per
video in the background, and both players show live progress while it works.
The video can be watched the whole time. Previews appear once the storyboard
is complete.

---

## 1. Decisions

| # | Decision |
|---|---|
| 1 | **The server generates storyboards.** The app only downloads and shows them (§2). |
| 2 | **160×90 tiles, one frame every 5 s** (every 2 s for videos under 5 min), 10×10 tiles per JPEG sheet. |
| 3 | **Fast or exact mode is picked per file**, based on its keyframe spacing (§4.3). |
| 4 | **Status lives in the database:** `storyboard_status` + `storyboard_progress` (+ `storyboard_error`), returned by `GET /api/files`. |
| 5 | **Generation starts automatically** for every new video file: download jobs, HLS jobs and uploads. |
| 6 | **Progress is visible** in the web frontend and the Windows app, in the library and in the player. |
| 7 | **No forced backfill.** Older files show "No storyboard", with **Generate now** in the file's ⋯ menu, plus a **Generate all missing** action for the whole library. |
| 8 | **Failed** storyboards can be retried; **ready** ones can be regenerated. |

---

## 2. Why the desktop app can't generate these by itself

The app only reaches videos as HTTP streams. Every jump to a new position is
a new range request, and the server takes **~1–4 s to return the first bytes**
of each one (measured from `vlc.log`).

| Client-side option | Why it doesn't work |
|---|---|
| Grab a frame live on hover | 1–4 s per hover position, so the preview lags far behind the cursor |
| Pre-grab a frame every 5 s in the background | ~2,000 seeks per 3 h film: roughly the **whole file (~3 GB) downloaded again** |

There's also a libvlc 3 constraint: after `Media.Parse()` on a network URL,
playing a **new** `Media` for the same URL crashes libvlc natively (see
`LinkCloudPlayer/Services/MediaInfoService.cs`).

**The server has the files on local disk**, so it can do the job in a few
minutes per film with no network transfer. YouTube works the same way.

---

## 3. Storyboard format

- One frame every **5 s** (`intervalSec = 2` when the video is under 5 min).
- Each frame scaled into a **160×90** tile, letterboxed to keep the aspect ratio.
- Tiles packed **10×10 per JPEG sheet** (1600×900 px; 100 frames ≈ 8.3 min of video).

**Size and time for a 3 h film:** 2,160 frames → 22 sheets → **about 3–5 MB**,
generated in **about 1.5–3 min** (fast mode) or roughly **10–30 min** (exact
mode, which decodes every frame; used only for files with sparse keyframes).

### Files on disk

```
storage/.storyboards/<fileId>/index.json
storage/.storyboards/<fileId>/sb_000.jpg … sb_021.jpg
```

- **Keyed by file id**, not by `stored_name`. Stored names are now real file
  names (text that traces back to remote servers), so no user-controlled text
  ever reaches a storyboard path.
- **The leading dot** keeps the folder apart from real files, the same
  convention as `storage/.tmp/` (`sanitizeFilename` strips leading dots, so no
  stored file can be called `.storyboards`).
- **Work happens in** `storage/.storyboards/<fileId>.tmp/`. When it's done,
  the old folder is removed and the temp folder is renamed into place, so a
  half-written storyboard is never served.

### Manifest (`index.json`)

```json
{
  "version": 1,
  "generatedAt": "2026-12-02T10:15:00Z",
  "mode": "fast",
  "intervalSec": 5,
  "tileWidth": 160,
  "tileHeight": 90,
  "columns": 10,
  "rows": 10,
  "count": 2160,
  "durationSec": 10800.4,
  "sheets": 22
}
```

`generatedAt` changes on every regeneration, so clients use it in their cache
keys (§7.2).

### Tile lookup for time `t` (seconds)

```
index = clamp(floor(t / intervalSec), 0, count - 1)
sheet = floor(index / (columns * rows))
cell  = index % (columns * rows)
x     = (cell % columns) * tileWidth
y     = floor(cell / columns) * tileHeight
```

---

## 4. Backend (`link-cloud/backend`)

### 4.1 Database: migration `006_storyboards.sql`

```sql
ALTER TABLE files
  ADD COLUMN storyboard_status ENUM('none','queued','processing','ready','failed')
      NOT NULL DEFAULT 'none',
  ADD COLUMN storyboard_progress TINYINT UNSIGNED NOT NULL DEFAULT 0,
  ADD COLUMN storyboard_error VARCHAR(255) NULL;
```

- Also add the columns to `src/db/schema.sql`. `db:init` builds fresh installs
  from it and pre-marks existing migrations as applied.
- Existing rows start as `'none'`. That's the "Generate now" state.
- Add the three columns to `PUBLIC_COLUMNS` in `fileController.js`, so
  `GET /api/files` (with or without `?include=state`), rename and restore all
  return them.
- Non-video files stay `'none'` forever. Clients only offer generation when
  `mime_type` starts with `video/` (after `guessMime`).

### 4.2 Status lifecycle

```
none ──(auto on new file / Generate now / Generate all)──► queued
queued ──(worker picks it up)──► processing (progress 0→100)
processing ──► ready          (storyboard_error = NULL)
processing ──► failed         (storyboard_error = short reason)
ready / failed ──(Regenerate / Retry)──► queued
```

| Status | Meaning | UI |
|---|---|---|
| `none` | Never generated | "No storyboard", plus **Generate now** in the menu |
| `queued` | Waiting (one runs at a time) | "Storyboard queued" |
| `processing` | ffmpeg running | "Generating storyboard… 42%" |
| `ready` | Done | Nothing; hover previews just work |
| `failed` | ffmpeg or I/O error | "Storyboard failed", plus **Retry** in the menu; the reason appears in Details |

### 4.3 Generation job

**Queue.** A new `src/queues/storyboardQueue.js` defines a separate BullMQ
queue, `storyboards`, so a slow ffmpeg run never delays downloads.
- **Concurrency 1.**
- **`jobId: sb-<fileId>`** (BullMQ refuses plain integers as ids). Clicking
  Generate twice, or on two PCs, can't queue the same file twice.
- `attempts: 1`. A failure becomes `failed` and the user can press Retry.
- Exports `enqueueStoryboard(fileId, { force })`, which:
  - sets `storyboard_status='queued'`, `progress=0`, `error=NULL`;
  - adds the job;
  - with `force`, first removes a finished or failed BullMQ job with the same
    id, which BullMQ would otherwise treat as a duplicate.

**Worker.** A second BullMQ `Worker` in the existing worker process
(`src/workers/downloadWorker.js` → it can stay one process; the job logic goes
in a new `src/services/storyboardService.js`). Reusing the existing process
means no new pm2/systemd entry. Steps:
1. Load the file row. Skip it (back to `none`) if it's gone, trashed or not a
   video. Set `processing`.
2. Run `ffprobe` for the duration, then pick `intervalSec` (5, or 2 under 5 min)
   and compute `count = ceil(duration / intervalSec)`.
3. **Measure keyframe spacing** from the packet flags, without decoding (about 1 s):
   ```bash
   ffprobe -v error -select_streams v:0 -read_intervals "%+300" \
     -show_entries packet=pts_time,flags -of csv=p=0 "<file>"
   ```
   If the average gap is **≤ intervalSec**, use **fast** mode. Otherwise use
   **exact** mode.
   (Measured on `Bethlehem.Kudumba.Unit…H.265.mkv`: average gap 1.59 s,
   maximum 2.00 s → fast.)
4. Generate into the temp folder with two ffmpeg runs, at low CPU priority:
   - **Tiles:** one 160×90 JPEG per frame, so `-progress` moves forward every
     `intervalSec` of video. (Packing sheets in the same run only reported
     progress once per finished sheet, which meant 4.5% jumps on a 3 h film.)
     ```bash
     ffmpeg -hide_banner -loglevel error -nostats -progress pipe:1 \
       <decode> -i "<file>" -map 0:v:0 -an -sn -dn \
       -vf "fps=1/<intervalSec>,scale=160:90:force_original_aspect_ratio=decrease,pad=160:90:(ow-iw)/2:(oh-ih)/2" \
       -fps_mode passthrough -q:v 2 -start_number 0 "<tmp>/f_%05d.jpg"
     ```
     `<decode>` is `-skip_frame nokey` in fast mode. In exact mode it's
     `-skip_loop_filter all`: every frame is decoded, with deblocking skipped
     (invisible at 160×90). FFmpeg older than 5 gets `-vsync passthrough`
     instead of `-fps_mode`.
   - **Sheets:** `ffmpeg -framerate 1 -start_number 0 -i f_%05d.jpg -vf tile=10x10 -q:v 5 -start_number 0 sb_%03d.jpg`.
     Then the `f_*.jpg` files are deleted. The manifest's `count` is the exact
     number of tiles written.
5. **Progress.**
   - Divide `out_time_us` from `-progress pipe:1` by the duration (both modes).
   - Call `job.updateProgress({ fileId, userId, status, progress })` on every
     whole-percent change. Write `storyboard_progress` to the database every 5%
     only, plus on every status change.
6. Write `index.json`, then swap the temp folder into place (§3).
7. Set `ready`, `progress = 100`. Before saving, check the row still exists and
   isn't purged; if it's gone, delete the folder instead.
8. **On error:**
   - delete the temp folder;
   - set `failed` with a short `storyboard_error` (for example "ffmpeg exited
     with code 1: Invalid data found…", trimmed to 255 characters);
   - log the full stderr tail.

   Playback is never affected.

**Process hygiene.**
- Use the `env.hls.ffmpegPath` that already exists. Add `FFPROBE_PATH`
  (default `ffprobe`) to `env.js`, next to it.
- `spawn` gets an argument array (never a shell string), `windowsHide: true`.
- Kill the child process when the worker shuts down (SIGTERM/SIGINT handler).
- If ffmpeg or ffprobe isn't found at startup, log a warning. Jobs then fail
  with "ffmpeg not installed" instead of crashing.

### 4.4 Where generation is triggered automatically

Call `enqueueStoryboard(fileId)` right after each `INSERT INTO files` for a
`video/*` file (use `utils/mimeGuess.js`):

| Path | Location (branch `feature`) |
|---|---|
| Plain / piece downloads | `services/downloadService.js` (~line 594) |
| HLS downloads (AJBrowser) | `services/hls/hlsDownloadService.js` (~line 457) |
| Resumable uploads | `services/uploadService.js` `finish()` (~line 150) |

Use the `insertId` from the insert. An enqueue failure (for example Redis
being down) is only logged and never fails the download or upload; the file
stays `none` and can be generated later.

### 4.5 Recovery after a restart

This happens at **worker** startup (`workers/storyboardWorker.js`).
Storyboards are the worker's job, so an API restart doesn't affect them.
- For rows that are `queued`/`processing` but have **no BullMQ job, or a
  finished/failed one**, enqueue them again. Trashed rows go back to `none`.
- On shutdown, the worker kills FFmpeg and sets the file back to `queued`, so
  the next start picks it up again.
- A job BullMQ itself flags as stalled (the worker died mid-run) gets retried
  by BullMQ. The worker always starts from a clean temp folder.

### 4.6 Live progress (API process)

- A new `services/storyboardEvents.js` listens to `QueueEvents('storyboards')`
  `progress`, mirroring `queueBridge.js`. It keeps a small in-memory map
  `fileId → {status, progress}`, which is more current than the database's 5%
  steps, and emits each update on an event bus filtered by `userId`.
- **SSE:** the existing `GET /api/jobs/events` stream also sends
  `event: storyboard` frames, `{ file_id, status, progress, error }`. The web
  dashboard already holds that connection. A separate event name keeps these
  apart from download-job `progress` frames, whose ids are job ids.

### 4.7 Endpoints (`routes/files.js`, all `requireAuth` + ownership via `findOwned()`)

Fixed paths go **before** the `/:id` routes, like `/trash` and `/bulk`.

| Route | Does |
|---|---|
| `GET /api/files/storyboards/active[?ids=1,2]` | `{ files: [{ id, storyboard_status, storyboard_progress, storyboard_error }] }`: this user's `queued`/`processing` files, plus the listed `ids` whatever their status, so a poller learns how they ended. Uses live values from the in-memory map when present. The Windows app polls this. |
| `POST /api/files/storyboards/generate-missing` | Queues every live (not trashed) video of this user whose status is `none` or `failed`. Returns `{ queued: n }`. |
| `POST /api/files/:id/storyboard` | Generate now / Retry / Regenerate. Body `{ force?: true }` (force is required to redo a `ready` one). Returns `400` for non-video, `409` if already `queued`/`processing`, otherwise the updated file. |
| `GET /api/files/:id/storyboard` | `index.json`, or `404` unless the status is `ready`. |
| `GET /api/files/:id/storyboard/:sheet.jpg` | One sheet. `sheet` must match `^\d{1,4}$` and be `< sheets`. The path is built from the id and the number only. |

- Headers for the manifest and sheets: `Cache-Control: private, max-age=86400`.
  The app's cache key includes `generatedAt`, so regeneration never serves stale images.
- Rate limit `generate-missing` and `POST …/storyboard` with a new
  `storyboardLimiter` (60 requests per 10 min per user).
- The desktop app's `HttpClient` already carries the cookie, so `?token=` isn't needed.

### 4.8 Cleanup

- **Purge** (`trashService.purge`, used by permanent delete, empty trash and
  the 30-day sweep): also `rm -rf storage/.storyboards/<fileId>/`. If a job is
  queued, remove it too.
- **Move to trash:** keep the storyboard, so a restore keeps previews. Don't
  start new generation for trashed files.
- **Storage usage** (`userUsageBytes`) keeps counting only `size_bytes`.
  Storyboards are about 0.15% extra and aren't counted against the user.

---

## 5. Web frontend (`link-cloud/frontend`)

- **`api/client.js`:** add `generateStoryboard(id, force)`,
  `generateMissingStoryboards()` and `getStoryboard(id)`.
- **`hooks/useJobStream.js`:** also listen for `storyboard` events and pass
  them up, so `Dashboard` patches the matching file's status and progress in place.
- **`FileList.jsx`:**
  - For video files, show a small status line or badge: "Generating storyboard… 42%",
    "Storyboard queued", "Storyboard failed", or "No storyboard".
  - Add the buttons Generate now / Retry / Regenerate (FileList has no ⋯ menu
    yet; add one if it's cleaner).
  - Add a **Generate all missing (n)** button above the list, shown when n > 0.
- **`VideoPlayer.jsx`:**
  - Add a hover tooltip on the seek bar: time and the storyboard tile, drawn as
    a CSS `background-image` on the sheet with `background-position` from §3.
    Show it while dragging too.
  - Load the manifest when the player opens if the file is `ready`, and when a
    `ready` event arrives while it's open.
  - While the file is `processing`, the tooltip shows the time plus
    "Previews 42%".

---

## 6. Windows app: data and services

- **`Models/FileItem.cs`:** add `StoryboardStatus` (string), `StoryboardProgress`
  (int), `StoryboardError` (string?) and the helper `IsVideo`.
- **`Services/ApiClient.cs`:** add `GenerateStoryboardAsync(id, force)`,
  `GenerateMissingStoryboardsAsync()`, `GetActiveStoryboardsAsync()`,
  `GetStoryboardManifestAsync(id)` (returns null on 404) and
  `GetStoryboardSheetAsync(id, n)`.
- **New `Services/StoryboardService.cs`:**
  - **Polling:** while any file the app knows is `queued`/`processing`, poll
    `GET /api/files/storyboards/active` every **3 s**. Update `LibraryStore`'s
    cards and raise `StoryboardChanged(fileId)`. When the list comes back
    empty, stop polling. Restart polling after a Generate action, or after a
    library refresh shows an active file.
  - **Sheets:** load sheets lazily (the one under the cursor first) and cache
    them on disk at
    `%LocalAppData%\LinkCloudPlayer\storyboards\<fileId>_<generatedAt ticks>\`.
    Delete older folders for the same file id.
  - **Never** block playback on any of this.

---

## 7. Windows app: UI

### 7.1 Library (`Views/LibraryView.*`)
- **Card ⋯ menu** (`BuildCardMenu`, `LibraryView.Actions.cs`), video files only:
  - `none` → **Generate storyboard**
  - `queued` / `processing` → disabled item "Generating storyboard… 42%"
  - `failed` → **Retry storyboard**
  - `ready` → **Regenerate storyboard**
- **Card badge:** a small progress line or overlay on the poster while
  `queued`/`processing`; nothing when `ready` or `none` (keeps cards clean).
- **Details dialog:** a "Storyboard" row with the status, and the
  `storyboard_error` when it failed.
- **Generate all missing:** an item in the library header's menu, "Generate
  missing storyboards (n)", shown only when n > 0. A toast confirms:
  "Queued 7 storyboards".

### 7.2 Player (`Views/PlayerControlsWindow.*`)
Extend the existing `SeekTooltip` (now a time label) into a card:

```
┌────────────────┐
│   160×90 tile  │   ← Image, Source = CroppedBitmap(sheet, tileRect)
├────────────────┤
│    1:12:04     │   ← existing SeekTooltipText
└────────────────┘
```

- **`ShowSeekHover(fraction)`:** compute `t`, then the tile rect (§3), and set
  the image. Cache `CroppedBitmap`s per index so one isn't allocated on every
  mouse move.
- **Position:** keep the card clamped inside the seek bar (the current tooltip
  clamping logic).
- **Dragging:** show it while scrubbing too; that's when it's most useful.
- **Not ready:** time only. While `processing`, add a small line "Previews 42%".
- **Becoming ready mid-playback:** subscribe to `StoryboardChanged` for the
  open file. When it becomes `ready`, load the manifest and previews start
  working without reopening.
- **Sheet not loaded yet:** show time only for that moment, then the tile once
  it arrives.
- The native video surface draws over WPF overlays, but the tooltip lives in
  `PlayerControlsWindow` (its own window), so this isn't affected.

---

## 8. Edge cases

| Case | Handling |
|---|---|
| Audio files / other types | Never queued; no menu items |
| Videos under 5 min | 2 s interval |
| Manifest `durationSec` ≠ libvlc length | Always clamp the index |
| File trashed while queued/processing | Worker skips it if still trashed at start; a finished storyboard is kept for restore |
| File purged mid-generation | Worker checks at the end and deletes its output |
| Two PCs press Generate | `jobId sb-<fileId>` dedups; second gets `409` |
| Server restart mid-job | Re-enqueued at startup (§4.5) |
| ffmpeg missing | Jobs fail with a clear error; feature otherwise inert |
| Corrupt / unreadable video | `failed` + reason; Retry available |
| Very sparse keyframes | Exact mode (§4.3) |

---

## 9. Build order

1. **Backend:** migration + `schema.sql`, `storyboardQueue`, `storyboardService`
   (fast and exact modes), worker, triggers, recovery, bridge + SSE, endpoints,
   cleanup.
2. **Test on the server:** run `db:migrate`, deploy, then **Generate now** on
   Bethlehem via curl. Check the timing, size and the sheets.
3. **Windows app:** model + API, `StoryboardService`, card menu / badge /
   details, header "Generate missing", player tooltip.
4. **Web frontend:** API, SSE events, FileList status + buttons, VideoPlayer
   hover preview.
5. **Docs:** update `feature-roadmap.md` (endpoint table and player row) and
   mark this doc as implemented.

## 10. Effort estimate

| Part | Size |
|---|---|
| Backend queue, worker, both modes, progress | ~250 lines |
| Endpoints, triggers, recovery, bridge, cleanup, migration | ~150 lines |
| Windows service, menu/badge/details, player tooltip | ~250 lines |
| Web frontend status, buttons, hover preview | ~150 lines |
| Server setup | ffmpeg/ffprobe (already used for HLS), `npm run db:migrate`, restart API + worker |

## 11. Implementation notes and deploying

**Where the code is**

| Part | Files |
|---|---|
| Backend | `db/migrations/006_storyboards.sql`, `schema.sql`, `queues/storyboardQueue.js`, `services/storyboardService.js`, `services/storyboardEvents.js`, `workers/storyboardWorker.js` (started from `downloadWorker.js`), `controllers/storyboardController.js`, `routes/files.js`, triggers in `downloadService.js` / `hls/hlsDownloadService.js` / `uploadService.js`, cleanup in `trashService.js`, SSE in `jobController.js`, `FFPROBE_PATH` in `config/env.js` |
| Windows app | `Models/Storyboard.cs`, `FileItem.cs` / `FileCard.cs` (status, badge), `Services/StoryboardService.cs` (polling), `Services/StoryboardPreview.cs` (manifest, sheets, disk cache), `ApiClient.cs`, `LibraryStore.ApplyStoryboard`, card menu + header button (`LibraryView.*`), Details row, seek hover card (`PlayerControlsWindow.*`) |
| Web frontend | `api/client.js`, `hooks/useJobStream.js`, `pages/Dashboard.jsx`, `components/FileList.jsx`, `components/MediaPlayer.jsx`, `components/VideoPlayer.jsx`, `App.css` |

UI wording: the apps call storyboards **"previews"** / **"seek previews"**.
The library header shows an image icon with a count when videos are missing
previews; clicking it is "Generate all missing".

**Tested locally:** generation with FFmpeg (gyan.dev 2024 build) on two
7-minute test videos: keyframes every 2 s → fast mode, 2 s; every 20 s →
exact mode, 9 s; 84 tiles, 1 sheet, progress in smooth steps. Windows app and
web frontend build cleanly. Not yet run against a real server.

**Deploy steps (server)**
1. Pull the backend and frontend changes.
2. `npm run db:migrate` (applies `006_storyboards.sql`).
3. Check `ffprobe` is installed next to `ffmpeg` (`ffprobe -version`); set
   `FFPROBE_PATH` in `.env` if it isn't on the PATH.
4. Restart **both** the API and the worker (PM2).
5. Build and deploy the frontend.
6. Press **Generate previews** on one film (or "Generate all missing") and
   watch the worker log: it prints the frames, sheets, mode and time per video.
