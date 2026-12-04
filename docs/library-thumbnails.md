# Library thumbnails and media info, made on the server

**Status:** planned 2026-12-04, not started
**Touches:** `link-cloud/backend` (branch `r2-cloud`), `link-cloud/frontend`
and `LinkCloudPlayer`
**Not in scope:** seek-bar previews ("storyboards", see
[seek-preview-thumbnails.md](seek-preview-thumbnails.md)), which already come
from the server. Custom thumbnails (pick a frame, upload an image) come later
(§10).
**Git:** this work runs no git commands. The user handles branches and commits.

The library shows a poster image for each video, like YouTube's thumbnails,
plus its duration, resolution, codecs and audio and subtitle languages. Today
**each PC works all of this out for itself**, slowly, by streaming every video.
This plan moves the work to the server: it runs **once per file**, and
every client downloads a small JPEG plus a few database columns.

---

## 1. Decisions

| # | Decision |
|---|---|
| 1 | **The server makes the thumbnail and reads the media info**, with ffmpeg/ffprobe, in a new small BullMQ job, `media-info`. |
| 2 | **It's a separate job from storyboards.** It takes about a second, while a storyboard takes minutes and, for R2 files, downloads the whole video first. |
| 3 | **Thumbnail:** one 640 px wide JPEG (about 40–80 KB), a frame 10% into the video, or 30% if that frame is nearly black. |
| 4 | **Media info lives in the database** and comes back from `GET /api/files`. |
| 5 | **Runs automatically** for every new video or audio file, and **existing files are backfilled automatically** at low priority, because it's cheap. |
| 6 | **R2 files are read through a signed URL** with input seeking, so only a few MB are fetched, never the whole file. |
| 7 | **The Windows app's `MediaInfoService` is deleted entirely.** There's no fallback for older servers, so the server must be deployed first (§9). |
| 8 | **The web frontend shows the same thumbnails** in its file list. |

---

## 2. Why the current approach is slow

`LinkCloudPlayer/Services/MediaInfoService.cs` does this **for each file, on
each PC**:

| Step | Cost |
|---|---|
| `Media.Parse(ParseNetwork)` over HTTP, to read duration, tracks and languages | Up to 20 s timeout |
| Plays the stream from 10% (`:start-time`), a new range request | ~1–4 s before the server sends the first bytes, plus 1.5 s of network caching |
| Skips 3 decoded frames, keeps the 4th | Software decoding (`--avcodec-hw=none`), slow for HEVC and 4K |
| If the frame is dark, seeks to 30% and grabs again | Another range request, up to 20 s timeout |
| **One file at a time**, and **paused while the player is open** | A large library takes most of an hour |
| Saved to `%LocalAppData%\LinkCloudPlayer\cache\<id>_<size>.jpg/.json` | **Per PC**: a second PC, or a reinstall, starts over |

So each video costs roughly **5–45 s and several MB of streaming, on every
PC**. Once files are on R2, every PC also pulls those bytes through the server.
The web app gets no thumbnails or media info at all.

**The server can do the same job in about a second**, from local disk or with
a short ranged read from R2, and do it once.

---

## 3. Data

### 3.1 Migration `008_media_info.sql`

```sql
-- Library thumbnail + media info, made by the media-info job
-- (docs/library-thumbnails.md in LinkCloudPlayer).
ALTER TABLE files
  ADD COLUMN media_status ENUM('none','queued','processing','ready','failed')
      NOT NULL DEFAULT 'none',
  ADD COLUMN media_error VARCHAR(255) NULL,
  ADD COLUMN media_info JSON NULL,
  ADD COLUMN duration_ms BIGINT UNSIGNED NULL,
  ADD COLUMN thumb_location ENUM('local','r2') NULL,
  ADD COLUMN thumb_key VARCHAR(255) NULL,
  ADD COLUMN thumb_generated_at TIMESTAMP NULL,
  ADD INDEX idx_files_media_status (media_status);
```

- Also add the columns to `src/db/schema.sql`, the same way 006/007 did.
- `duration_ms` is its own column, so lists can sort and filter by length later
  without parsing JSON.
- `thumb_key` is the R2 key when `thumb_location = 'r2'`. Local thumbnails
  have a fixed path built from the id (§3.3), so they need no key.
- Add `media_status, media_error, media_info, duration_ms, thumb_generated_at`
  to `PUBLIC_COLUMNS` in `controllers/fileController.js`. `thumb_location` and
  `thumb_key` stay internal.

### 3.2 `media_info` JSON

```json
{
  "version": 1,
  "width": 1920,
  "height": 1080,
  "videoCodec": "hevc",
  "audio": [ { "codec": "eac3", "language": "eng" }, { "codec": "aac", "language": "hin" } ],
  "subtitles": [ { "codec": "subrip", "language": "eng" } ],
  "container": "matroska,webm",
  "bitRate": 5400000
}
```

- **Raw values from ffprobe:** codec names like `hevc`/`eac3` and ISO 639
  language codes. Each client turns them into readable names (the Windows app
  already has `CodecNames` and `LanguageNames`; `CodecNames` moves out of
  `MediaInfoService.cs` into its own file, with its table switched from
  libvlc FourCCs to ffprobe codec names).
- `width` is the **display** width, already corrected for the sample aspect
  ratio (SAR), the same as the current client code does.
- Audio-only files get `width`/`height`/`videoCodec` as `null`, and no
  thumbnail.

### 3.3 Thumbnail files

```
local:  storage/.thumbnails/<fileId>.jpg
R2:     thumbnails/<fileId>/<generatedAt>.jpg
```

- **Keyed by file id**, never by name, like storyboards.
- The leading dot keeps the folder apart from real files (`sanitizeFilename`
  strips leading dots).
- Written to `<fileId>.jpg.tmp` first, then renamed, so a half-written image is
  never served.
- On R2, **a new key per generation**, the same pattern as `r2Prefix()` in
  `storyboardService.js`. The old key is deleted after the database points to
  the new one.
- **Where it goes:** to R2 when the video is on R2 or on its way there
  (`storage_location !== 'local'`) and R2 is configured. Otherwise local. The
  rule is the same as `storyboardGoesToR2()`.

---

## 4. Backend job (`link-cloud/backend`)

### 4.1 Queue: `src/queues/mediaInfoQueue.js`

- Its own BullMQ queue, `media-info`, so it never waits behind a long
  storyboard or download.
- **Concurrency 2.** Each job is short and mostly I/O.
- `jobId: mi-<fileId>`, so the same file can't be queued twice.
- `attempts: 2` with a 30 s backoff. A brief R2 or network hiccup shouldn't
  leave a file with no thumbnail.
- Exports `enqueueMediaInfo(fileId, { force, priority })` and
  `autoEnqueue(fileId, mimeType, name)`, mirroring `storyboardQueue.js`.
  Backfill jobs use a **lower priority** than new files.

### 4.2 Worker: `src/workers/mediaInfoWorker.js` + `src/services/mediaInfoService.js`

Started from `downloadWorker.js`, like `storyboardWorker.js`: no new pm2 entry.

1. Load the row. Skip it (back to `none`) if it's gone, purged or trashed.
   Skip anything that isn't `video/*` or `audio/*` (after `guessMime`). Set
   `processing`.
2. **Pick the source:**
   - local file (`storage_location` is `local`, `queued` or `uploading`, or a
     local spare exists): `storage.filePath(stored_name)`;
   - on R2 only: `r2.signedGetUrl(r2_key, { expiresIn: 600 })`. ffmpeg and
     ffprobe read it over HTTPS with range requests.
3. **Probe:**
   ```bash
   ffprobe -v error -show_format -show_streams -of json "<src>"
   ```
   This gives duration, the first video stream (codec, width, height, SAR) and
   every audio and subtitle stream (codec, `tags.language`). Build
   `media_info` (§3.2).
4. **Thumbnail (video only, when duration > 0):**
   ```bash
   ffmpeg -hide_banner -loglevel error -ss <10% of duration> -i "<src>" \
     -frames:v 1 -vf "scale=640:-2,signalstats,metadata=print:key=lavfi.signalstats.YAVG:file=-" \
     -q:v 3 -y "<tmp>.jpg"
   ```
   - **`-ss` before `-i`** seeks by the container index straight to the
     nearest keyframe. On R2 that's a few range requests, a few MB, not the
     whole file.
   - **Dark check:** if `YAVG` (average brightness, 0–255) is under about 18,
     run again at 30% and keep that frame. That's the rule the app uses now.
   - **HDR/10-bit sources** go through `format=yuv420p` before the JPEG
     encoder. Proper tone mapping is left for later; a slightly washed-out
     poster is acceptable.
   - Low CPU priority, the same as storyboards.
5. **Save the thumbnail:** local rename, or `r2.putBuffer(key, body,
   'image/jpeg')` and delete the previous key.
6. **Update the row** in one statement: `media_status='ready'`, `media_info`,
   `duration_ms`, `thumb_location`, `thumb_key`, `thumb_generated_at = NOW()`,
   `media_error = NULL`. Check the row still exists first. If it was purged,
   delete the new thumbnail instead.
7. **On error:** `failed`, plus a short `media_error` (trimmed to 255
   characters). Log the stderr tail. A probe that works but a frame grab that
   fails still saves the media info and sets `ready` with no thumbnail.

**Process hygiene** is the same as `storyboardService.js`: `spawn` with an
argument array, `windowsHide: true`, a 60 s timeout per ffmpeg/ffprobe run,
the child process killed on worker shutdown, and `env.hls.ffmpegPath` +
`FFPROBE_PATH`.

### 4.3 Automatic triggers

Call `mediaInfo.autoEnqueue(...)` right next to each existing
`storyboards.autoEnqueue(...)`:

| Path | Location (`r2-cloud`) |
|---|---|
| Plain / piece downloads | `services/downloadService.js` (~line 601) |
| HLS downloads | `services/hls/hlsDownloadService.js` (~line 469) |
| Resumable uploads | `services/uploadService.js` (~line 163) |

It never throws. If Redis is down, the file stays `none` and the backfill
picks it up later.

**R2 upload order:** the R2 upload job **doesn't need to wait** for this job
(it waits for storyboards). If the file moves to R2 mid-job, the worker
already holds its source path or URL. A local file deleted mid-read makes the
job fail, and the retry (`attempts: 2`) reads it from R2.

### 4.4 Backfill and recovery (worker startup)

- **Backfill:** queue every live (not trashed) video or audio row with
  `media_status = 'none'` at backfill priority, in batches of 200 so Redis isn't
  flooded. With concurrency 2 at about 1–3 s each, a 1,000-file library
  finishes in roughly 15–25 minutes, once, for everyone.
- **Recovery:** rows that are `queued`/`processing` with no live BullMQ job
  are queued again, the same as `storyboardWorker.js`.
- `failed` rows aren't retried automatically. **Regenerate** (§4.5) retries
  them.

### 4.5 Endpoints (`routes/files.js`, all `requireAuth` + `findOwned()`)

| Route | Does |
|---|---|
| `GET /api/files/:id/thumbnail` | The JPEG. Local: streamed with `Cache-Control: private, max-age=31536000, immutable`. R2: `302` to a signed URL (10 min). `404` when there isn't one. Clients add `?v=<thumb_generated_at>` so a regenerated thumbnail gets a new URL. |
| `POST /api/files/:id/media-info` | Regenerate (thumbnail + info). Body `{ force?: true }`. `409` if already queued/processing. Rate-limited by a new `mediaInfoLimiter`. |

Like the stream endpoint, the thumbnail route also accepts `?token=` /
cookie auth (`requireAuthQueryOrCookie`), so a plain `<img src>` works in the
web app.

### 4.6 Cleanup

- **Purge** (`trashService.purge`): delete `storage/.thumbnails/<id>.jpg` or
  the R2 key, and cancel any queued job.
- **Trash:** keep the thumbnail, so restore keeps the poster.
- **Move to R2 later** (manual "Move to R2"): the thumbnail can stay local. It
  is tiny, and the endpoint serves either location. (Optional: copy it over in
  `r2UploadWorker` to keep the server disk truly clean.)
- Not counted in the user's storage usage.

---

## 5. Windows app (`LinkCloudPlayer`)

### 5.1 Removed

- **`Services/MediaInfoService.cs`: deleted** (the LibVLC instance, the queue,
  the frame grab, the `%LocalAppData%\LinkCloudPlayer\cache` folder).
- `MainWindow.xaml.cs`: no more creating it, disposing it, or setting
  `Paused` when the player opens or closes.
- `LibraryStore`: no more `GetCached` / `Enqueue` / `OnInfoReady`.
- **One-time cleanup at startup:** delete the old `cache` folder (it holds
  only `.jpg`/`.json` files from the old service). The deletion runs in the
  background and failures are ignored.

### 5.2 Model (`Models/FileItem.cs` + a new `Models/MediaInfo.cs`)

- `FileItem` gets `MediaStatus`, `MediaError`, `DurationMs` (long?),
  `ThumbGeneratedAt` (DateTime?) and `MediaInfo` (deserialised from
  `media_info`).
- The new `MediaInfo` class matches §3.2. `FileCard` and `DetailsPanel` keep
  their current properties (`Width`, `Height`, `VideoCodec`, `AudioCodecs`,
  `AudioLanguages`, `SubtitleLanguages`, `DurationMs`), computed from the
  server data and run through `CodecNames`/`LanguageNames`.
- `DetailsPanel`'s "probing…" state becomes `MediaStatus is "queued" or
  "processing"`. `failed` shows `MediaError`.

### 5.3 New `Services/ThumbnailCache.cs`

- **Key:** `<fileId>_<thumbGeneratedAt ticks>.jpg` under
  `%LocalAppData%\LinkCloudPlayer\thumbnails\`. A regenerated thumbnail has a
  new key. Older files for the same id are deleted when the new one is saved.
- **Load order for a card:** memory (a frozen `BitmapImage`) → disk → download.
- **Downloads:** `ApiClient.GetThumbnailAsync(id, generatedAt)` (it follows
  the R2 redirect), **4 at a time** through a `SemaphoreSlim`, cards
  **visible on screen first** (the virtualised list asks as items appear).
  It runs whether or not the player is open: about 50 KB per image doesn't
  compete with playback.
- Decoded at display size (`DecodePixelWidth`) to keep memory low with large
  libraries.
- Files with `MediaStatus = ready` but no `ThumbGeneratedAt` (audio, or a
  frame grab that failed) keep the current placeholder.
- `LibraryStore.ThumbnailFor(file)` (used by Trash) goes through the same
  cache.

### 5.4 Live updates

The app needs to see `queued/processing → ready` without a manual refresh:

- Extend the existing `StoryboardService` 3 s poll, or the shared
  `GET /api/files/storyboards/active`, to include `media_status` changes, or
  add `GET /api/files/media-info/active?ids=` with the same shape. **Pick
  whichever is less code when building.** A combined
  "active background work" endpoint is preferred.
- On `ready`, `LibraryStore` updates the card's `FileItem`, and the card asks
  `ThumbnailCache` for the image.

---

## 6. Web frontend (`link-cloud/frontend`)

- `FileList.jsx`: a poster column / card image:
  `<img loading="lazy" src="/api/files/:id/thumbnail?v=<thumb_generated_at>">`,
  with a placeholder when there isn't one.
- Show `duration_ms` (and resolution, if there's room) next to the size.
- The SSE stream (`/api/jobs/events`) gets an `event: media-info` frame
  `{ file_id, media_status, thumb_generated_at }`, so new thumbnails appear
  live. The pattern is the same as `storyboardEvents.js`.

---

## 7. Edge cases

| Case | Handling |
|---|---|
| Audio files | Probed for duration, codec and language; no thumbnail; placeholder in the UI |
| Non-media files | Never queued; stay `none` |
| Very short video (< 1 s) | Grab at `0` |
| Frame at 10% and 30% both dark | Keep the 30% frame anyway |
| Broken / unreadable file | `failed` + reason; Regenerate available |
| File purged mid-job | Worker checks at the end and deletes its output |
| File moves to R2 mid-job | The retry reads from R2 (§4.3) |
| R2 signed URL expires mid-job | 10 min is far beyond a 60 s job timeout |
| HDR / 10-bit | Converted to `yuv420p`; may look a little flat (tone mapping later) |
| Older Windows app against new server | Keeps working with its own client-side thumbnails (new columns are just ignored) |
| New Windows app against old server | **Not supported**: no thumbnails or durations. Deploy the server first (§9). |

---

## 8. Expected result

| | Now | After |
|---|---|---|
| Work per video | 5–45 s, **on every PC** | About 1–3 s, **once**, on the server |
| Data per video, per client | Several MB of video stream | About 50 KB JPEG |
| A new PC opening a 500-video library | Most of an hour of background streaming | About as long as 25 MB of images takes to download |
| Paused while watching | Yes | No need |
| Web app | No thumbnails, no durations | Both |
| App code | ~350 lines of LibVLC frame-grab code | ~120 lines of cache + download code |

---

## 9. Build order

1. **Backend:** migration 008 + `schema.sql`, `mediaInfoQueue`,
   `mediaInfoService` (probe, frame grab, dark check, local/R2 save), worker
   with backfill and recovery, triggers, endpoints, purge cleanup, live
   events.
2. **Test on the server:** `npm run db:migrate`, restart the API and worker,
   watch the backfill in the worker log. Check one local file and one R2 file
   with curl (`/api/files/:id/thumbnail`), and that `GET /api/files` returns
   the new columns.
3. **Windows app:** model, `ThumbnailCache`, `LibraryStore`/`FileCard`/
   `DetailsPanel` changes, live updates. **Delete `MediaInfoService`** and the
   old cache folder.
4. **Web frontend:** thumbnails and durations in `FileList`, SSE event.
5. **Docs:** mark this doc implemented. Update `feature-roadmap.md`
   (endpoints) and the backend's `PLAN.md`/`R2_PLAN.md` where they mention
   thumbnails.

## 10. Later: custom thumbnails

Not built now, but the design leaves room:

- **Pick a frame** from the player ("Use this frame as thumbnail"), via
  `POST /api/files/:id/media-info { atSec }` → the same job with a given `-ss`.
- **Upload an image** → resized on the server, saved as the thumbnail.
- Either one sets a future `thumb_custom BOOLEAN` column so Regenerate and
  backfill never overwrite it. Only that column is added later; the rest of
  §3 stays as it is.

## 11. Effort estimate

| Part | Size |
|---|---|
| Backend queue, worker, probe/grab, R2/local save | ~220 lines |
| Migration, endpoints, triggers, backfill, cleanup, events | ~130 lines |
| Windows app cache, model, store changes (net after deleting `MediaInfoService`) | ~150 added, ~350 removed |
| Web frontend | ~60 lines |
| Server setup | Nothing new: ffmpeg/ffprobe are already there for storyboards; `npm run db:migrate` + restart API and worker |
