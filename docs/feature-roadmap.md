# Link Cloud Player — Feature Roadmap

Status: **Phases 0–2 done; Phase 3 next** · Decisions agreed (section 6) · Created 2026-11-30 · Updated 2026-12-01

This document is the plan for the next round of features in the Windows player
(`LinkCloudPlayer`) and the backend changes in `link-cloud` that they need.

**Guiding decision:** all user data — watch progress, playlists, collections,
favourites, share links, trash — lives **on the server**, not on the PC. The app
keeps only a small offline cache so it still works when the server is briefly
unreachable. That way the same library state shows up on every PC and,
later, in the web app.

---

## 1. Where we are today (after Phase 2)

### Windows app
| Area | Current state |
|---|---|
| Library | `GET /api/files?include=state` held in `LibraryStore`: hero banner, compact "Continue Watching" tiles, "My List" row, poster grid ("My Library") with a watched tick. Search box. |
| Player | LibVLC, audio/subtitle tracks, stream cache proxy (`StreamCacheProxy.cs`), seek-bar preview thumbnails from server-made storyboards (`StoryboardPreview.cs`, see `seek-preview-thumbnails.md`). |
| Watch state | **On the server** (`file_state`) via `ProgressSync.cs`: resume points, watched, favourite. Changes made offline are queued per server and user and sent later. The old local `progress.json` is imported once. |
| Card actions | Full menu (right-click or hover "⋯"): play, My List, mark as watched, share links, download, details, rename, delete. Multi-select with a bottom action bar. |
| Side panels | Details, Downloads and Trash (`Views/Panels/`), opened from the card menu and header buttons. |
| Icons | Segoe Fluent Icons via `Glyphs.cs` for new UI; older `Path` geometries remain in `LibraryView.xaml`. |

### Backend (`link-cloud/backend`, Express + MySQL)
| Endpoint | Used by app? | Notes |
|---|---|---|
| `POST /api/auth/login`, `GET /api/auth/me` | yes | Cookie JWT, 7-day expiry. |
| `GET /api/files` | yes | Per-user list, excludes trashed files, includes `display_name`; `?include=state` adds watch state. |
| `PUT`/`PATCH /api/files/:id/state`, `POST /api/state/import` | yes | Watch state (Phase 2). |
| `GET /api/files/:id/stream` | yes | Accepts cookie **or** `?token=`. |
| `GET /api/files/:id/download` | yes | Cookie auth, Range support; file name is the display name if set. |
| `PATCH /api/files/:id`, `DELETE /api/files/:id`, Trash, bulk | yes | DELETE now moves to the Trash; `?permanent=1` deletes for good. |
| `POST /api/files/:id/share`, `/api/shares`, public `/api/s/:token` | yes | Scoped, expiring, revocable share links. |
| `/api/files/:id/storyboard[/:n.jpg]`, `POST /api/files/:id/storyboard`, `/api/files/storyboards/{active,generate-missing}` | yes | Seek-bar previews: status, generate/retry/regenerate, manifest and sprite sheets. `GET /api/files` also returns `storyboard_status/progress/error`. See `seek-preview-thumbnails.md`. |
| `/api/files/:id/thumbnail`, `POST /api/files/:id/media-info`, `/api/files/media-info/active` | yes | Library thumbnails and media info, made once per file by the server. `GET /api/files` also returns `media_status/media_error/media_info/duration_ms/thumb_generated_at`. See `library-thumbnails.md`. |
| `/api/jobs/*` | no | Download-from-URL jobs, SSE progress events, `GET /api/jobs/usage`. |
| `/api/uploads/*` | no | Resumable chunked uploads. |

Schema changes go in `backend/src/db/migrations/NNN_name.sql` (applied by
`npm run db:migrate`) **and** are mirrored into `backend/src/db/schema.sql`
for fresh installs. The latest migration is `005_file_state_sync.sql`
(adds `file_state.progress_updated_at`); `004_library_features.sql` created
every table in 3.1, including the ones for Phase 4.

### Known gaps / problems
1. ~~Resume points don't sync, and can mix between accounts/servers on one PC.~~ **Fixed in Phase 2** — state lives on the server.
2. ~~The only "link" the app could build embedded the user's full 7-day JWT.~~
   **Fixed in Phase 1** — "Copy share link" uses scoped share-link tokens.
   `BuildStreamUrl` still embeds the JWT and must stay internal to the player
   (LibVLC); it must never be copied or shared.
3. ~~Delete is permanent and instant — no undo.~~ **Fixed in Phase 1** — Trash with Undo and a 30-day sweep.
4. No way to organise videos beyond search. *(Phases 3–4)*

---

## 2. Design language

### Icons — Segoe Fluent Icons
Use the icon font built into Windows 11 (`Segoe Fluent Icons`, falling back to
`Segoe MDL2 Assets` on Windows 10). Native look, no package, crisp at any DPI,
colour follows `Foreground`.

```xml
<FontFamily x:Key="IconFont">Segoe Fluent Icons, Segoe MDL2 Assets</FontFamily>
<TextBlock FontFamily="{StaticResource IconFont}" Text="&#xE74D;" FontSize="16" />
```

Proposed glyphs (verify each in Character Map before use):

| Action | Glyph | Action | Glyph |
|---|---|---|---|
| Play | `E768` | More (⋯) | `E712` |
| Play from beginning | `E72C` | Info / Details | `E946` |
| Delete | `E74D` | Download | `E896` |
| Copy link | `E71B` | Share | `E72D` |
| Add / Add to list | `E710` | Collection (folder) | `E8B7` |
| Playlist | `E90B` | Favourite (outline / filled) | `E734` / `E735` |
| Watched (eye) | `E890` | Rename | `E8AC` |
| Home | `E80F` | Movies (video) | `E714` |
| TV shows | `E7F4` | Audio | `E8D6` |
| Search | `E721` | Filter | `E71C` |
| Sort | `E8CB` | Grid view / List view | `F0E2` / `E8FD` |
| Shuffle | `E8B1` | Repeat | `E8EE` |
| Next / Previous | `E893` / `E892` | Upload | `E898` |
| Open folder | `E838` | Restore (undo) | `E7A7` |
| Storage | `EDA2` | Settings | `E713` |
| Check / select | `E73E` | Close / cancel | `E711` |

The existing `Path` geometries can stay where they are already used; new UI
uses the icon font, and old ones are migrated opportunistically.

### Shared UI building blocks (built once in Phase 0, used everywhere)
- **Dark context menu style** — rounded, `#1F1F1F`, icon column + label + optional shortcut text, submenus, separators, red "danger" item style for Delete.
- **Toast host** — bottom-right stacked notifications ("Link copied", "Download complete — Open folder", "Moved to Trash — Undo").
- **Dialog host** — in-window modal (like the existing resume prompt) for confirmations and small forms (new playlist name, share-link expiry).
- **Card "⋯" button** — appears on hover in the top-right of both poster cards and Continue Watching tiles; opens the same menu as right-click.
- **Side panel** — slides in from the right for Details, and for the download queue.

---

## 3. Server-side design

One migration, `004_library_features.sql`, adds everything the phases below need.
It can also be split up and shipped phase by phase.

### 3.1 Schema

```sql
-- Per-file user state: resume point, watched, favourite.
-- Files already belong to exactly one user (files.user_id), so file_id is the key.
CREATE TABLE IF NOT EXISTS file_state (
  file_id         INT UNSIGNED NOT NULL PRIMARY KEY,
  position_ms     BIGINT UNSIGNED NOT NULL DEFAULT 0,
  duration_ms     BIGINT UNSIGNED NOT NULL DEFAULT 0,
  watched         TINYINT(1) NOT NULL DEFAULT 0,
  favorite        TINYINT(1) NOT NULL DEFAULT 0,
  last_watched_at TIMESTAMP NULL,
  progress_updated_at DATETIME(3) NULL,      -- client time of the last resume-point write (added by 005)
  updated_at      TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  FOREIGN KEY (file_id) REFERENCES files(id) ON DELETE CASCADE
);

-- Collections (unordered folders) and playlists (ordered) share one table.
CREATE TABLE IF NOT EXISTS lists (
  id          INT UNSIGNED AUTO_INCREMENT PRIMARY KEY,
  user_id     INT UNSIGNED NOT NULL,
  kind        ENUM('collection','playlist') NOT NULL,
  name        VARCHAR(200) NOT NULL,
  description VARCHAR(1000) NULL,
  cover_file_id INT UNSIGNED NULL,           -- thumbnail to show; NULL = first item
  created_at  TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  updated_at  TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
  FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE,
  FOREIGN KEY (cover_file_id) REFERENCES files(id) ON DELETE SET NULL,
  UNIQUE KEY uq_lists_user_kind_name (user_id, kind, name)
);

CREATE TABLE IF NOT EXISTS list_items (
  list_id   INT UNSIGNED NOT NULL,
  file_id   INT UNSIGNED NOT NULL,
  position  INT UNSIGNED NOT NULL DEFAULT 0, -- order within a playlist; ignored for collections
  added_at  TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (list_id, file_id),
  FOREIGN KEY (list_id) REFERENCES lists(id) ON DELETE CASCADE,
  FOREIGN KEY (file_id) REFERENCES files(id) ON DELETE CASCADE,
  INDEX idx_list_items_order (list_id, position)
);

-- Share links: scoped to one file, expiring, revocable.
-- Only a hash of the token is stored; the raw token exists only in the URL.
CREATE TABLE IF NOT EXISTS share_links (
  id          INT UNSIGNED AUTO_INCREMENT PRIMARY KEY,
  user_id     INT UNSIGNED NOT NULL,
  file_id     INT UNSIGNED NOT NULL,
  token_hash  CHAR(64) NOT NULL UNIQUE,      -- sha256(token) hex
  allow_download TINYINT(1) NOT NULL DEFAULT 1,
  expires_at  TIMESTAMP NULL,                -- NULL = never (discouraged)
  revoked_at  TIMESTAMP NULL,
  hits        INT UNSIGNED NOT NULL DEFAULT 0,
  created_at  TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE,
  FOREIGN KEY (file_id) REFERENCES files(id) ON DELETE CASCADE
);

-- Trash + rename.
ALTER TABLE files
  ADD COLUMN display_name VARCHAR(512) NULL AFTER original_name,
  ADD COLUMN deleted_at   TIMESTAMP NULL,
  ADD INDEX idx_files_user_deleted (user_id, deleted_at);
```

Notes:
- `progress_updated_at` (migration `005_file_state_sync.sql`) holds the *client's* timestamp of the last resume-point write, for last-write-wins. `updated_at` is the server's own "row changed" time and can't be used for that.
- If a file is ever shared between users later, `file_state` becomes `(user_id, file_id)` — not needed now.
- Trashed files still count against the storage quota until purged. That is the honest behaviour, and the usage bar should say so.
- A file that is in the trash disappears from lists and share links stop working, but the rows are kept so a restore brings everything back.

### 3.2 Endpoints

All need `requireAuth` unless marked **public**. Every handler checks ownership
through the existing `findOwned` pattern.

**Files**
| Method & path | Body / query | Result |
|---|---|---|
| `GET /api/files` | `?include=state` | Adds `display_name`, and with `include=state`, each file's `state` (`position_ms`, `duration_ms`, `watched`, `favorite`, `last_watched_at`, `progress_updated_at`), or `null` if never played or marked. Excludes trashed files. `PATCH /:id` (rename) and `POST /:id/restore` also return the file's `state`. |
| `PATCH /api/files/:id` | `{ display_name }` | Rename (display only; the file on disk keeps its name). `null` resets it. |
| `DELETE /api/files/:id` | — | **Changes meaning:** moves the file to Trash (`deleted_at = NOW()`). |
| `DELETE /api/files/:id?permanent=1` | — | Real delete (old behaviour). |
| `GET /api/files/trash` | — | Trashed files, newest first, with `purge_at`. |
| `POST /api/files/:id/restore` | — | Clears `deleted_at`. |
| `DELETE /api/files/trash` | — | Empty Trash. |
| `POST /api/files/bulk` | `{ action: 'trash'\|'restore'\|'delete', ids: [] }` | Bulk version, for multi-select. |

A sweep, like the existing stale-upload sweep, permanently deletes files trashed
more than **30 days** ago.

**Watch state**
| Method & path | Body | Result |
|---|---|---|
| `PUT /api/files/:id/state` | `{ position_ms, duration_ms, client_updated_at, last_watched_at? }` | Upsert resume point. **Last-write-wins** on `client_updated_at` (clamped to the server's clock, so a PC with a fast clock can't lock others out), so an older offline write can't overwrite a newer one. Past 95% the file is marked `watched=1` and its position is reset to 0. `position_ms: 0` clears the resume point (the app uses this for "Remove from Continue Watching"). `last_watched_at` is only sent by Undo, to put a video back in its old place in Continue Watching. Returns `{ state }` — the other PC's, if this write was older. |
| `PATCH /api/files/:id/state` | `{ watched?, favorite?, client_updated_at? }` | Toggle flags. Marking watched **or** unwatched also clears the resume point. Returns `{ state }`. |
| `DELETE /api/files/:id/state/progress` | `{ client_updated_at? }` | "Remove from Continue Watching" (same as a `PUT` with position 0). For the web app; the Windows app uses the `PUT`. |
| `POST /api/state/import` | `{ items: [{ file_id, position_ms, duration_ms, updated_at }] }` | One-time upload of the old local `progress.json`; skips files that aren't the user's or are trashed, and never overwrites newer server data. Max 1000 items; the app sends batches of 150 (the server's JSON body limit is 32 KB). |

**Collections & playlists**
| Method & path | Body | Result |
|---|---|---|
| `GET /api/lists` | `?kind=playlist\|collection` | Lists with `item_count` and cover file id. |
| `POST /api/lists` | `{ kind, name, description? }` | Create. |
| `GET /api/lists/:id` | — | List with ordered items, each with its file and state. |
| `PATCH /api/lists/:id` | `{ name?, description?, cover_file_id? }` | Edit. |
| `DELETE /api/lists/:id` | — | Delete the list (the videos are kept). |
| `POST /api/lists/:id/items` | `{ file_ids: [], position? }` | Add. Already-present items are ignored. |
| `DELETE /api/lists/:id/items/:fileId` | — | Remove one item. |
| `PUT /api/lists/:id/order` | `{ file_ids: [] }` | Full reorder after drag-and-drop. |
| `GET /api/files/:id/lists` | — | Which lists contain this file, so menus can show ticks. |

**Share links**
| Method & path | Body | Result |
|---|---|---|
| `POST /api/files/:id/share` | `{ expires_in: '24h'\|'7d'\|'30d'\|<seconds>, allow_download }`. Seconds must be 60 s to 365 days (the app's *Custom…* box allows 1 hour to 365 days). Defaults: `7d`, `allow_download: true`. | `{ id, url, download_url, expires_at }`. The raw token is returned only here. |
| `GET /api/shares` | `?file_id=` | Active links (no tokens). |
| `DELETE /api/shares/:id` | — | Revoke. |
| `GET /api/s/:token` | **public** | Streams inline with Range support (reuses `fileController.stream` logic). 404 if expired, revoked or trashed. |
| `GET /api/s/:token/download` | **public** | Download with `Content-Disposition: attachment`, if `allow_download`. The file name is the display name, if set. |

Public routes live under `/api/s/` rather than `/s/`, because the production
nginx config only forwards `/api/` to the backend. The base of the returned URL
comes from the request, or from `PUBLIC_BASE_URL` if that is set.

Tokens: 32 random bytes, base64url. They're looked up by `sha256(token)`, so a
database leak doesn't leak working links. Public routes get their own rate
limiter (`middleware/rateLimit.js`), and every hit increments `hits`.

**Already existing, to wire into the app later**
- `POST /api/jobs` + `GET /api/jobs/events` (SSE) — "Add from URL".
- `/api/uploads` — "Upload from PC".
- `GET /api/jobs/usage` — storage bar.

### 3.3 Web app follow-ups (after the Windows app is done — decision 6)
Done in Phase 1: `GET /api/files/:id/download` uses the display name, and
the web app's Delete moves files to the Trash.
`frontend/src/components/FileList.jsx`, `VideoPlayer.jsx` and `MediaPlayer.jsx`
can adopt the same endpoints, so resume points, playlists and the trash behave
the same in the browser.

---

## 4. App-side architecture

Pieces in `LinkCloudPlayer` (✅ = built, ⏳ = later phase):

| Piece | Status | Responsibility |
|---|---|---|
| `Services/ApiClient.cs` (extended) | ✅ Phase 1–2 endpoints · ⏳ lists | Typed methods for every endpoint above. |
| `Services/LibraryStore.cs` | ✅ files + state · ⏳ lists | Single in-memory source of truth: files + state + lists. Raises change events so the hero, Continue Watching, grid, sidebar counts and open panels all refresh together. Also does rename/trash/restore/delete. |
| `Services/ProgressSync.cs` | ✅ | Replaced `WatchProgressStore`. Applies every change locally at once, then sends it. While playing it sends `PUT …/state` at most every ~15s, and straight away on pause, seek, end and close. Every change goes through an **offline queue** on disk (`%LocalAppData%\LinkCloudPlayer\<server-host>\<user-id>\pending-state.json`). The queue is sent right away, retried every 30s while it fails, and sent again on the next library refresh or app start. On 401 it signs in again with the saved login. Also does the one-time `progress.json` import. |
| `Services/DownloadManager.cs` | ✅ | Queue of downloads to disk: progress, speed, cancel, retry, resume after interruption (HTTP Range, `<name>.<file id>.lcpart`), "Show in folder". |
| `Services/AppSettings.cs` | ✅ | `settings.json`: last download folder, share-link "Allow download" default. |
| `Services/ClipboardHelper.cs` | ✅ | Clipboard writes that retry when another app holds the clipboard. |
| `Services/LocalCache.cs` | ⏳ Phase 5 (offline mode) | Last library snapshot per server and user (fast start, offline view). Phase 2 needed only the per-server/user folder for the offline queue, which `ProgressSync` creates itself, and the import marker is the renamed `progress.imported.json`. |
| `Themes/Controls.xaml` | ✅ | Icon font, `IconButton` style, dark menu styles, panel buttons. |
| `Views/Controls/` | ✅ `Glyphs`, `MenuBuilder`, `ToastHost`, `DialogHost`, `SidePanel` · ⏳ `Sidebar` (Phase 3) | Shared UI building blocks. |
| `Views/Panels/DetailsPanel.xaml` | ✅ details + share links · ⏳ lists it belongs to | File details + technical info (read by the server, see `library-thumbnails.md`) + share links with Revoke. |
| `Views/Panels/TrashPanel.xaml`, `Views/Panels/DownloadsPanel.xaml` | ✅ | Side panels for now; become sidebar pages in Phase 3. |
| `Views/LibraryView.Actions.cs` | ✅ | Card menu, share links, download, delete/trash, rename, details, multi-select, shortcuts. |
| `Views/ListView.xaml` | ⏳ Phase 4 | One playlist or collection. |

### Migrating the local resume points
On the first login after the update:
1. Read `progress.json`.
2. `POST /api/state/import` with every entry whose `file_id` exists in this user's `GET /api/files`.
3. On success, rename it to `progress.imported.json`. It stays as a backup and is never read again.
   If **none** of its entries match this user's files it is left in place,
   since it may belong to another account or server. (The old file has no
   server in it, so ids that happen to exist on a different server would be
   imported there. This is accepted, since there is one server in practice.)

Only entries whose file id belongs to the signed-in user are sent, so a second
account on the same PC doesn't import the first account's history.

---

## 5. Phases

Each phase ships on its own and leaves the app fully working.

### Phase 0 — Foundations
- [x] Icon font resource + `IconButton` style. (`Themes/Controls.xaml`, glyph constants in `Views/Controls/Glyphs.cs`)
- [x] Dark `ContextMenu` / `MenuItem` styles (icons, submenus, danger item). Menus are built in code with `Views/Controls/MenuBuilder.cs`.
- [x] `ToastHost` and `DialogHost`. (`Views/Controls/`, hosted in `MainWindow.xaml`; dialogs: `ShowAsync` / `ConfirmAsync` / `PromptAsync`; toasts support an action button and a progress bar)
- [x] Hover **"⋯" button** on poster cards and Continue Watching tiles.
- [x] `LibraryStore` holds the files; views bind to it. (`Services/LibraryStore.cs`)

(The temporary Debug-only *Developer* submenu with test toasts and dialogs was removed once Phase 1 used them for real.)
Known limit: while a video plays, its native video surface draws over the toast and dialog hosts.

**Done when:** right-click and "⋯" open the same styled menu on both card types, and a test toast and dialog render correctly.

### Phase 1 — Video actions
Backend: trash columns, trash/restore endpoints, share links, `display_name` + `PATCH`.

- [x] **Card menu**, in this order:
  Play · Play from beginning · ─ · Add to playlist › · Add to collection › · Favourite · Mark as watched · ─ · Copy share link › · Download to PC · ─ · Details · Rename · ─ · Delete
  (the playlist, collection, favourite and watched items appear once their phases ship)
  A right-click or "⋯" on a card that is part of a multi-selection opens a short menu for the selection instead (Download N files · Select all · Clear selection · Delete N files). It has no "Delete permanently" item; use Shift+Delete for that.
- [x] **Download to PC** — save dialog (remembers the last folder) → `DownloadManager`. A progress toast and Downloads panel with cancel and retry. "Show in folder" when done. Resumes after a network drop (data goes to `<name>.<file id>.lcpart` first).
- [x] **Copy share link** — clicking it copies a **7-day** link straight away. The submenu offers *24 hours · 7 days · 30 days · Custom…* and an *Allow download* toggle (on by default, remembered in `settings.json`). Copies the URL and shows a "Link copied" toast. The Details panel lists active links with **Revoke**.
- [x] **Copy download link** — in the same submenu; copies the `/api/s/:token/download` URL (always allows downloading).
- [x] **Delete** — confirmation dialog with thumbnail, title and size ("Moves to Trash. Permanently deleted after 30 days."). Then a "Moved to Trash — Undo" toast. Shift+Delete, or "Delete permanently" (shown when Shift is held while opening the menu), skips the trash, with a stronger warning.
- [x] **Trash** — restore, delete permanently, empty Trash, days left until purge. A side panel for now (header button); it becomes a sidebar page in Phase 3.
- [x] **Details panel** — name, original file name, size, date added, source URL, duration, resolution, video/audio codecs, audio and subtitle languages. Codecs and subtitles are read for newly probed files only; files probed before this version show what was read then.
- [x] **Rename** — dialog that sets `display_name`; "Reset to original" option. Downloads then save under the new name (`<display name>.<original extension>`).
- [x] **Multi-select** — a tick on hover (or Ctrl+click / Shift+click). A bottom action bar shows *N selected · Download · Delete · Select all · Clear* ("Add to playlist" comes with Phase 4). While anything is selected, a plain click toggles too.
- [x] Keyboard: `Enter` play, `Delete` trash, `Ctrl+C` copy share link (7 days), `Ctrl+A` select all, `Esc` clear selection. They act on the selection, or else on the card under the mouse.

Backend (link-cloud): migration `004_library_features.sql` (all tables from 3.1), `PATCH /api/files/:id`,
Trash endpoints + hourly sweep (`TRASH_RETENTION_DAYS`), `POST /api/files/bulk`, share links
(`controllers/shareController.js`, public `/api/s/:token`), downloads named after the display name.
The web app's Delete now moves files to the Trash too (its confirm text says so).

**Done when:** a video can be downloaded, shared with an expiring link that opens in a browser while logged out, trashed, restored and permanently deleted. Everything shows up the same way after restarting the app.

### Phase 2 — Watch state on the server
Backend: `file_state`, state endpoints, import endpoint, `?include=state`.

- [x] `ProgressSync` replaces `WatchProgressStore`. Continue Watching, the hero and the resume prompt read server state (`GET /api/files?include=state`).
- [x] Offline queue + flush on reconnect. It sits under `PlayerView` and doesn't depend on its stream reconnect: queued changes are saved to disk and retried every 30s, on refresh and on the next start.
- [x] One-time import of `progress.json` (section 4).
- [x] **Mark as watched / unwatched** (card menu and multi-select menu, with Undo that brings back the resume point), and a green watched tick in the top-right of poster cards (the "⋯" button takes its place on hover). Playing past 95% marks a video watched too.
- [x] **Favourite** toggle: "Add to My List" / "Remove from My List" (also for a multi-selection, with Undo) → a "My List" row on Home, between Continue Watching and My Library.
- [x] "Remove from Continue Watching" calls the server (and its Undo puts the video back in the same place).

Backend (link-cloud): migration `005_file_state_sync.sql`, `controllers/stateController.js`
(`PUT`/`PATCH /api/files/:id/state`, `DELETE /api/files/:id/state/progress`,
`POST /api/state/import` in `routes/state.js`), `?include=state` on `GET /api/files`.

Known limits:
- A PC that already has the app open picks up another PC's progress when the library refreshes (Refresh button or next start), not live.
- Seeking back to under 30s and closing keeps the older resume point (unchanged from before; it protects "Play from beginning").

**Done when:** you watch 10 minutes on PC A, open PC B, and Continue Watching resumes at the same spot. Pulling the network cable mid-video loses at most ~15s of progress after reconnecting.

### Phase 3 — Browse and sort videos into groups
Client-only (uses data from Phases 1–2).

- [ ] **Left sidebar:** Home · Movies · TV Shows · Audio · My List · Playlists · Collections · Downloads · Trash, with a storage bar at the bottom.
- [ ] **Automatic sorting into types:** extend `TitleParser` to detect episodes (`S01E02`, `1x02`, `Episode 5`, `EP05`) → *TV Shows*. Video files that aren't episodes → *Movies*. `audio/*` → *Audio*.
- [x] **Series view:** one card per show → a show page with seasons as tabs, episode list with progress, "Resume S01E04" button. Episode detection (`S01E02`, `S1 E2`, `Season 1 Episode 2`, `1x02`, `Episode 5`, `EP05`) is in `TitleParser`; grouping and the show page are in `Views/LibraryView.Series.cs`. A display name that reads as an episode wins over the file name, so renaming a badly named file to "Show S01E03" puts it into its show. Shows can also be set by hand and saved on the server (`files.series_*`, `POST /api/files/series`): see PLAN.md, "Series". (The *TV Shows* sidebar section is still to do.)
- [ ] **Filter chips:** Language · Quality · Year · Watched/Unwatched · Size.
- [ ] **Sort:** Recently added · Name · Year · Size · Last watched.
- [ ] **Grid / list toggle.** The list view is a dense table (title, duration, size, quality, languages, added) for managing many files.
- [ ] Home rows: Continue Watching · My List · Recently Added · one row per recent collection.
- [ ] Search also covers display names, languages and collection names, with results grouped by type.

**Done when:** a mixed library splits into Movies, TV Shows and Audio with no manual work, and episodes of a show appear under one show card in the right order.

### Phase 4 — Collections and playlists
Backend: `lists`, `list_items`, list endpoints.

- [ ] **Collections:** create, rename, delete, set the cover. "Add to collection ›" submenu shows ticks + "New collection…". Collection page = grid of its videos.
- [ ] **Playlists:** create from the menu or from a multi-selection. Playlist page with drag-to-reorder, total duration, **Play all**, **Shuffle**.
- [ ] **Player queue:** next/previous buttons, an "Up Next" side panel, repeat (off / all / one), shuffle.
- [ ] **Auto-play next:** at the end of an episode or playlist item, a 5-second "Up next" countdown card with *Play now* / *Cancel*.
- [ ] Optional **smart collections** (saved filters, e.g. "Hindi 1080p", "Unwatched movies"). Stored as a JSON filter on `lists`; needs an extra `kind`.

**Done when:** a playlist made on PC A plays in the same order on PC B, and auto-advances through to the end.

### Phase 5 — Extras (pick and choose)
- [ ] **Add from URL** — paste a link → `POST /api/jobs`, live progress from `/api/jobs/events`, and the new file appears in the library when done.
- [ ] **Upload from PC** — drag files onto the window → resumable upload via `/api/uploads`.
- [ ] **Storage bar** — `GET /api/jobs/usage` (shows trash usage separately).
- [ ] **Offline mode** — play downloaded videos straight from disk when the server is unreachable, then sync their progress once back online.
- [ ] **Mini player** — always-on-top, resizable picture-in-picture window.
- [ ] **Per-video memory** — remember the chosen audio track, subtitle track and volume for each video, and the preferred languages for each series (also stored in `file_state` / list metadata).
- [ ] **Subtitle downloads** — search and fetch subtitles for the current video.
- [ ] **Thumbnails on the server** — cache generated posters on the server so they aren't recomputed on every PC.
- [ ] **Settings page** — server URL, default download folder, default share-link expiry, auto-play next on/off, trash retention view, cache size, sign out.
- [ ] **Keyboard shortcut sheet** (`?`).
- [ ] **Watch history page** — everything watched, newest first, with "clear history".

---

## 6. Decisions (agreed 2026-11-30)

| # | Question | Decision |
|---|---|---|
| 1 | Default share-link expiry | **7 days.** The "Copy share link" submenu also offers 24 hours, 30 days and Custom. |
| 2 | Can people with a share link download the video? | **Yes, by default** (`allow_download = 1`). An "Allow download" switch turns it off for a link. |
| 3 | Trash retention | **30 days**, then permanently deleted by the sweep. Trashed files still count against storage until then. |
| 4 | Multiple accounts | **Keep every account separate. No sharing between accounts.** In practice there is one account (the admin); see the note below. `file_state` stays keyed by `file_id` alone. |
| 5 | Rename vs. download file name | **Downloads use the display name** (plus the original extension), e.g. `Sita Ramam.mkv`. Falls back to the original name when no display name is set. Applies to "Download to PC" and to share-link downloads (`Content-Disposition`). |
| 6 | Web app | **Later**, once the Windows app phases are done (see 3.3). The backend endpoints are built so the web app can adopt them unchanged. |

**Note on accounts:** link-cloud already has accounts. Every file has an
owner (`files.user_id`), and `/api/files` only returns the logged-in user's
files. The first account to register becomes the admin; after that,
registration is closed unless `ALLOW_REGISTRATION` is enabled. So today there is
one account, and all playlists, collections, resume points, Trash and share
links in this plan belong to it and follow it to any PC that logs in. No
account work is needed for this roadmap.

---

## 7. Suggested order of work

1. Phase 0 (app only).
2. Backend migration `004` — all tables at once, endpoints added per phase.
3. Phase 1 → Phase 2 → Phase 3 → Phase 4 → Phase 5 items as wanted.

Phase 2 can be moved ahead of Phase 1 if syncing resume points matters more
than video actions right now. The two don't depend on each other.
