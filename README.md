# Aperture Image Browser

<img src="https://raw.githubusercontent.com/FuncularLabs/Aperture/main/docs/logo.png" alt="Aperture Image Browser logo" width="120" align="right" />

*Index · browse · organize your local photos & video.*

[![Latest release](https://img.shields.io/github/v/release/FuncularLabs/Aperture?include_prereleases&sort=semver&color=blue&label=latest)](https://github.com/FuncularLabs/Aperture/releases)
[![Release date](https://img.shields.io/github/release-date-pre/FuncularLabs/Aperture?color=informational)](https://github.com/FuncularLabs/Aperture/releases)
[![Downloads](https://img.shields.io/github/downloads/FuncularLabs/Aperture/total?color=success)](https://github.com/FuncularLabs/Aperture/releases)
[![CI](https://github.com/FuncularLabs/Aperture/actions/workflows/ci.yml/badge.svg)](https://github.com/FuncularLabs/Aperture/actions/workflows/ci.yml)
[![Release](https://github.com/FuncularLabs/Aperture/actions/workflows/release.yml/badge.svg)](https://github.com/FuncularLabs/Aperture/actions/workflows/release.yml)

A fast, local image & video **browser and organizer** for Windows — an indexer and library
for the folders you already have. It replaces File Explorer for the "just let me look at my
photos" case: no multi-second waits on big, image-heavy folders like a Dropbox *Camera Uploads*
or a *Screenshots* dump.

> Built by [Funcular Labs](https://github.com/FuncularLabs) as a real-world showcase for
> **[FunkyORM](https://github.com/FuncularLabs/Funcular.FunkyOrm)**, our .NET micro-ORM —
> Aperture's SQLite data access runs on it.

Aperture keeps a **persistent local index + thumbnail cache**, so the first scan of a
folder is the only slow one; every open after that paints instantly. Everything stays
on your machine — it never uploads anything or phones home.

![Aperture Image Browser](docs/screenshot.png)

---

## Highlights

- **Union across folders.** Add folders from anywhere on disk and browse them as one
  date-sorted view; aliases, a show/hide checkbox on every folder and subfolder, and drag the
  top-level folders into the order you like. Indexing runs in the background with a progress
  bar along the bottom of the window, so you can keep browsing. Before it would download
  online-only cloud files, it asks whether to skip them, index them after the rest, or now
  (kept per folder if you like; change it from the folder's right-click menu). A folder on a
  drive that isn't plugged in, or a share that can't be reached, keeps its photos until it's back
  (unless another drive takes its letter meanwhile). Right-click a folder and tick **Show
  everything inside** to see the photos in all its subfolders too (Aperture remembers it for that
  folder), or choose **Open in File Explorer**.
- **Move to…** from a file's right-click menu moves it (or all of a selection) to another folder,
  with its tags and notes; it asks first when the folder is outside this library's folders.
  After the first move, it offers your recent and most-used folders, with **Choose a folder…**
  for any other. Cut and Copy put the whole selection on the clipboard, for Explorer (in quick
  view and the inspector pane, the item shown).
- **Delete** from the right-click menu, or `Del`, sends files to the Recycle Bin, asking first
  (until you tick **Never ask again**; the menu's **Ask before deleting** turns it back on).
  `Shift`+right-click shows **Delete permanently…**, and `Shift`+`Del` does the same; it always
  asks. In quick view, the keys and the right-click menu delete the item shown, and quick view
  moves on to the next; in the preview pane, its right-click menu does. Tags and notes stay with a
  file sent to the Recycle Bin, and go with one deleted permanently.
- **Separate libraries.** Keep a *Work* and a *Personal* library (or more) that never see
  each other's folders, tags, or search results. They're listed under **LIBRARIES** in the
  folder pane: click one to switch to it, drag one to reorder the list. Each library has its
  own index, thumbnail cache, and settings, and shows its item count.
- **One window.** Starting Aperture while it's already open brings the open window to the
  front (restored if it was minimized) instead of opening a second one.
- **Instant, virtualized grid** with five zoom levels (`Ctrl`+wheel / `Ctrl`+`±`) and
  square, center-cropped tiles, sorted by each item's date (a photo's own, or its file's time in
  local time: what the captions show as they come). A file whose name says more than its date
  shows the name on its tile too.
- **Collapsible date sections** that auto-collapse older buckets, so you land on ~2
  screenfuls instead of scrolling forever; grouped by day, week, month or year to suit both the
  photos and the window's width.
- **Tags & notes** per file — stored locally, keyed by path, and kept across re-indexing.
  Multi-select tagging; a tag manager; **import/export** as portable JSON to move
  annotations between machines.
- **Gmail-style search:** `tag:beach`, `note:trip`, `is:video`/`is:image`, `type:mp4`,
  `has:tag`, `camera:`, `folder:`, quoted values (`tag:"date night"`), bare words match
  everywhere — all AND-ed, with `tag:` clauses OR-ed together.
- **Quick view** (`Space` / `Enter` / double-click) — a full-screen quick-look with `←`/`→`
  paging and zoom (`Ctrl`+wheel at the pointer, `Ctrl`+`±`, `Ctrl`+`0` to fit; drag to look
  around a zoomed photo); right-click for the item's menu. Videos play in it: a video opens
  paused, with a play button in its middle, and `Space`, a click or the controls' play button
  plays and pauses it; a seek bar and the time show where it is. Repeat, mute and volume too (the first
  video plays muted; after that, each starts with the sound and repeat you last left).
- **Inspector pane** (dockable right or bottom) — large preview with zoom/pan, the item's
  tags & notes, and full EXIF/metadata.
- **Video thumbnails** via the Windows shell; open anything in its default app.
- **Keyboard-first, mouse-friendly.** Explorer-style arrow navigation, no modal dialogs on
  the hot paths. Window size/position/monitor and the folder-pane width are remembered. The
  toolbar wraps onto more lines in a narrow window, its search a small button until wanted.
- **Folder pane.** Hover a folder for its full path; right-click any folder for **Open
  containing folder**. Two folders of one name show where each is ("Pictures (Dropbox)").

---

## Getting started

The repo ships a small **sample library** so you can try it without pointing it at your
own photos:

1. Build & run (below).
2. Click **➕ Add Folder** and choose this repo's [`sample/`](sample) folder (or any subfolder).

### Build & run

Requires the **.NET 10 SDK**.

```powershell
dotnet build
dotnet run --project src/Aperture.App
dotnet test
```

Build a distributable single-file exe (needs the .NET 10 Desktop Runtime on the target):

```powershell
pwsh ./publish.ps1                 # framework-dependent (small)
pwsh ./publish.ps1 -SelfContained  # bundles the runtime (portable, larger)
```

→ `publish/Aperture.exe`

---

## Data & privacy

Everything is local. Each library keeps its index, thumbnail cache, and settings in a folder
of its own (`aperture.db`, `thumbs.db`, `settings.json`, plus a small `aperture.lock` that tells
any other copy of Aperture — on this PC or another, for a library on a shared drive — that the
library is open):

- Your first library, **Default**, lives in `%LOCALAPPDATA%\Aperture`.
- **New library…** (the **+** beside LIBRARIES) asks for a name and a folder of photos and
  videos to put in it, and keeps the new library's own files in
  `%LOCALAPPDATA%\Aperture Libraries\<name>` (or `<name> (2)`, and so on, if that folder is
  taken). **Open library…** adds a library that already exists, wherever it is.
- The list of your libraries is `%LOCALAPPDATA%\Aperture Libraries\catalogs.json`, and quick
  view's sound for videos (muted or not, and the volume) and whether they repeat is
  `playback.json` beside it. `preferences.json` beside them keeps **Move to**'s recent folders
  (the full paths of the folders you've moved files to) and whether **Delete** asks first.

**Delete library files** (right-click a library you aren't in) deletes only Aperture's own files
for it — the index, thumbnail cache, and settings, which hold that library's tags and notes.
It never deletes your photos or anything else in that folder. To reset Aperture completely,
close it and delete `%LOCALAPPDATA%\Aperture`, `%LOCALAPPDATA%\Aperture Libraries`, and the
folders of any libraries you added from elsewhere.

Set the `APERTURE_DATA_DIR` environment variable to run against one data folder instead (handy
for testing): Aperture then uses only that folder, ignores the library list, and shows no
libraries in the folder pane.

> **Upgrading from the older "Reel" build?** On first launch Aperture moves an existing
> `%LOCALAPPDATA%\Reel` store into the new location automatically — your index and tags
> carry across, once.

---

## Architecture

- **`Aperture.Core`** — indexer, `FileSystemWatcher`, thumbnail pipeline, SQLite storage,
  search/sort/caption engine, models. No WPF references; unit-tested in isolation.
- **`Aperture.App`** — WPF UI with a small hand-rolled MVVM, grid virtualization, hotkeys,
  and dialogs.
- **`Aperture.Core.Tests`** — xUnit tests over indexing, thumbnails, orientation, the
  watcher, union queries, formatting, search, tags, multi-item merges, tag recency, the
  import/export round-trip, and the data migration.

Thumbnails decode with **SkiaSharp** (JPEG/PNG/HEIC/WEBP) with a Windows shell fallback for
exotic formats and video frames. EXIF via **MetadataExtractor**.

Storage is **SQLite**, with the roots/items data access running on
**[FunkyORM](https://github.com/FuncularLabs/Funcular.FunkyOrm)** (Funcular Labs' own micro-ORM) —
the grid's union query is resolved via FunkyORM's `[RemoteProperty]` join attributes rather than
hand-written SQL. Schema DDL and the thumbnail BLOB store use raw `Microsoft.Data.Sqlite` (metadata
and thumbnail BLOBs live in two files so BLOBs don't bloat the metadata page cache).

---

## Sample library

[`sample/`](sample) is a small, redistributable demo library — free-license photographs
from [Lorem Picsum](https://picsum.photos) (Unsplash License) plus original synthetic
images and a short video. Nothing there is anyone's personal photo. See
[`sample/NOTICE.md`](sample/NOTICE.md); regenerate with
[`scripts/make-sample.sh`](scripts/make-sample.sh).

---

## Status

Daily-driver quality on Windows, backed by more than 1,300 unit tests. Built as a series of
milestones (indexer/cache → union grid → sections/sort/captions → daily-driver polish)
plus many rounds of usage feedback; see the commit history for the full trail.

## License

Code is [MIT](LICENSE). The bundled sample photographs are under the Unsplash License
(see [`sample/NOTICE.md`](sample/NOTICE.md)); the synthetic sample images/video are original.
