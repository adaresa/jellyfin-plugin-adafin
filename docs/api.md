# Adafin plugin API

The public contract between this plugin and the Adafin app. Routes live under `/adafin/v1/` on the
Jellyfin server, below any base path Jellyfin is served from.

## `GET /adafin/v1/capabilities`

What this server offers the app. **Anonymous**, so the app can ask before sign-in; it therefore never
carries user data, credentials or anything secret.

**200**, `Content-Type: application/json`, `Cache-Control: no-cache`:

```json
{
  "schema": 1,
  "plugin": { "name": "Adafin", "version": "1.0.0.0" },
  "features": {
    "seerr": { "url": "https://seerr.example.com" }
  }
}
```

| Field | Meaning |
| --- | --- |
| `schema` | Document version. Always `1` here; a client that does not know the schema treats the server as plain Jellyfin. |
| `plugin.name`, `plugin.version` | This plugin and its four-part version. |
| `features` | One object per feature, keyed by name. Empty when nothing is offered. |
| `features.seerr.url` | The admin's Seerr URL: absolute `http` or `https`, no credentials, query or fragment, no trailing slash. Absent when not set or not valid. |
| `features.manhwa` | Manhwa api 2 ([below](#manhwa-api-2)) when the admin has switched it on: `{ "api": 2, "base": "manhwa" }`. |
| `features.home` | The Home feed ([below](#home-feed)) when the admin has switched it on: `{ "api": 1, "continue": "home/continue", "new": "home/new", "hide": "home/continue/hide", "unhide": "home/continue/unhide" }`. |
| `features.notifications` | Phone notifications ([below](#notifications)) when the admin has switched them on: `{ "api": 1, "base": "notifications" }`. |
| any other `features.*` | **External features**, set by the admin as a JSON object (below). |

**404** when the admin has switched capabilities off, or on a server without this plugin. Clients treat 404 as
"plain Jellyfin, no extras".

### Client rules

- Ignore unknown fields and unknown features.
- Each feature that has an `api` number is versioned on its own. A client hides a feature whose `api` is newer than
  it speaks.
- Paths inside features are URI references, resolved against the document's own URL (RFC 3986). An absolute path
  such as `/x` is therefore on the server's origin.
- Treat a network failure or a 5xx as transient and keep the last answer.

### External features

The dashboard takes a JSON object whose values are objects, for services that run outside this plugin, for
example:

```json
{ "requests": { "api": 1, "base": "/requests/v1" } }
```

Each entry is copied into `features` as is. Entries that are not objects are dropped, and text that is not such
an object, or that repeats a name at any depth, is ignored whole. A feature this plugin serves itself (today
`seerr`) is never taken from here: an external entry of that name is always dropped, even while the plugin's own
Seerr URL is unset. The document is public: never put keys or tokens here.

With manhwa, Home or notifications switched on, the plugin's `manhwa`, `home` or `notifications` entry likewise wins over an external one.
Switched off, an external entry of that name is copied as is, like any other.

## Manhwa api 2

Comics and manhwa from Jellyfin **Books** libraries: one folder per series, one CBZ per chapter. A CBZ directly in
a library folder, or alone in its own folder, is a series of one. `ComicInfo.xml` is optional; Jellyfin reads it.
Other book formats are left out.

Routes are under `/adafin/v1/manhwa/` (the capability's `base`, resolved against the capabilities URL). They
need Jellyfin's normal authentication (an `Authorization: MediaBrowser … Token="…"` header, as for any Jellyfin
call); **401** without it. Everything is per caller: a series or chapter in a library the caller cannot open, or
hidden by their parental rules, is **404**, the same as one that does not exist. Every route is **404** while the
admin has manhwa switched off.

Ids are Jellyfin item ids (32 hex digits) and work with Jellyfin's own routes. Times are UTC ISO 8601. Fields
with no value are left out. Clients ignore fields they do not know.

### `GET manhwa/library`

Every series the caller can see, sorted by title. `Cache-Control: private, no-cache`.

```json
{
  "series": [
    {
      "id": "4f0c…",
      "title": "A Series",
      "cover": { "itemId": "9a1e…", "tag": "c2b5…" },
      "description": "…",
      "genres": ["Action"],
      "author": "A Writer",
      "chapters": 120,
      "read": 41,
      "addedAt": "2026-12-01T09:00:00Z",
      "lastReadAt": "2026-12-03T21:14:05Z",
      "new": ["120"],
      "newAt": "2026-12-01T09:00:00Z",
      "resume": { "chapterId": "77d2…", "number": "42", "page": 3, "pages": 61 }
    }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `title`, `description`, `genres` | The series folder's own (editable in Jellyfin's metadata editor); without them, the first chapter's overview and every chapter's genres. |
| `cover` | A Jellyfin image: `GET /Items/{itemId}/Images/Primary?tag={tag}` with Jellyfin's usual sizing parameters. The folder's image (a `folder.jpg` or `cover.jpg` beside the chapters, or one set in Jellyfin), else the first chapter in reading order that has one. Jellyfin gives every CBZ an image from its cover page, but not a series folder. Absent while Jellyfin is still extracting a new chapter's image (about a second per chapter after a scan finds it; longer during a large scan), or when it could not: show a placeholder and take the cover from a later load. |
| `author` | The folder's authors and writers in Jellyfin, else the first chapter's (ComicInfo `Writer`). Empty when none. |
| `chapters`, `read` | Chapter count, and how many the caller has finished. |
| `addedAt` | When the newest chapter was added. |
| `lastReadAt` | The latest `LastPlayedDate` among the chapters. Absent when never read. |
| `new`, `newAt` | Unread chapters added after `lastReadAt` (their numbers, or titles when unnumbered), and when the newest of them arrived. Empty, and `newAt` absent, for a series never read. |
| `resume` | Where to continue (below). Absent when every chapter is read. `resume.pages` is that chapter's page count (below). |

**Resume:** the chapter read last, at its saved page, if it is unfinished. After a finished chapter, the next
unread chapter after it, else the first unread one; for a series never started, the first chapter. A chapter
counts as started once it has a `LastPlayedDate`, a position or is finished.

### `GET manhwa/series/{id}`

One series with its chapters in reading order. `{id}` is a series `id` from the library. **404** for a chapter id
of a chapter in a folder.

```json
{
  "id": "4f0c…", "title": "A Series", "cover": { "itemId": "…", "tag": "…" },
  "description": "…", "genres": ["Action"], "author": "A Writer",
  "resume": { "chapterId": "77d2…", "number": "42", "page": 3, "pages": 61 },
  "chapters": [
    { "id": "77d2…", "number": "42", "title": "Chapter 42", "addedAt": "…", "read": false, "page": 3, "pages": 61,
      "lastReadAt": "…", "version": "3f9a0c1d2e4b5a69" }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `author` | As in the library. |
| `chapters[].number` | The chapter number as text ("53.5"): from the file name (`Chapter 0053.5`, `c12`, `#7`, or a name that is only a number), else ComicInfo's whole-number `Number`, else the title. Absent when there is none. Chapters sort by number; unnumbered ones last, by file name. |
| `chapters[].title` | Jellyfin's name for it (ComicInfo `Title`, or the file name). |
| `chapters[].read` | Finished by the caller (Jellyfin's `Played`). |
| `chapters[].page` | The saved page, 0-based; 0 when finished or not started. |
| `chapters[].pages` | Source pages in the chapter: the same number as `pages` in its pages document, counted from the CBZ's directory without reading any image. Absent when the file cannot be read as a CBZ of images. |
| `chapters[].version` | The chapter file's version, the same as `version` in its pages document. It changes when the file is replaced, so a client holding the chapter offline can tell its copy is stale. Absent when the file is missing. |

### `GET manhwa/chapters/{id}/pages`

The chapter's tiles in reading order, with sizes, so a reader can lay out the whole chapter before fetching any
image. Reading the file's size and date is the only file access when the tiles are cached; otherwise the page
headers are read once. `Cache-Control: private, no-cache`.

```json
{
  "id": "77d2…",
  "version": "3f9a0c1d2e4b5a69",
  "pages": 12,
  "tiles": [
    { "page": 0, "width": 720, "height": 1500 },
    { "page": 0, "width": 720, "height": 1500 },
    { "page": 1, "width": 720, "height": 900 }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `version` | Changes when the chapter's file is replaced (or the tile rules change). Put it in tile URLs. |
| `pages` | Source pages (images in the CBZ, ordered by file name, as Jellyfin's web reader orders them). |
| `tiles[n].page` | The 0-based source page tile `n` was cut from. |
| `tiles[n].width`, `height` | The tile's JPEG size in pixels. Stack tiles at full width, without gaps: they join seamlessly. |

**Tiles:** a page wider than 1,080 px is scaled to 1,080; narrower pages are never scaled up. A page is then cut
into the fewest tiles no taller than 20⁄9 of its width (1,600 px for a 720-wide strip), of near-equal height (they
differ by at most a pixel). A page that fits is one tile. Transparent areas are white.

**422** `{ "error": "chapter_unreadable" }` when the file is not a readable CBZ of images, or is beyond the
server's limits, checked from image headers before anything is decoded:

- a page over 24 megapixels (a JPEG that large is decoded at a smaller scale instead, if one fits);
- a page cut into more than 64 tiles (a strip taller than about 64 phone screens);
- a chapter of more than 4,096 tiles;
- a page file over 64 MiB.

### `GET manhwa/chapters/{id}/tiles/{n}?v={version}`

Tile `n` (0-based) as `image/jpeg`, quality 80. Tiles are cut when a chapter is added (in the background) or on
first request, and kept on the server's disk.

- With `v` equal to the chapter's version: `Cache-Control: private, max-age=31536000, immutable`. Without `v`:
  `private, no-cache`. Both carry a strong `ETag` and answer `If-None-Match` with **304**. No range requests.
- **404** when `n` is out of range, or when `v` names a version the server no longer has (the chapter was
  replaced; noticed within about 10 seconds): fetch `pages` again.
- **422** `{ "error": "chapter_unreadable" }` when the tile's page cannot be read or decoded. The server
  remembers the failure for that version of the chapter and answers at once next time.

### Progress

Reading progress is Jellyfin's own user data on the chapter item, the same as Jellyfin's web reader keeps it, so
both readers and every device agree. The plugin adds no progress route.

- **Unit:** `PlaybackPositionTicks = page × 10000`, where `page` is the 0-based source page. A tile's page is its
  `tiles[n].page`; to open at a saved page, scroll to its first tile (the first `n` whose `page` matches).
- **While reading:** `POST /UserItems/{chapterId}/UserData` with
  `{ "PlaybackPositionTicks": 30000, "LastPlayedDate": "2026-12-03T21:14:05Z" }`. Send the time the page was read,
  so a read made offline and sent later keeps its place. Leave `Played` out, so re-reading a finished chapter keeps
  it finished.
- **Chapter finished:** the same call with `{ "Played": true, "PlaybackPositionTicks": 0, "LastPlayedDate": "…" }`
  (or `POST /UserPlayedItems/{chapterId}`, which stamps the current time).
- **Mark unread:** `{ "Played": false, "PlaybackPositionTicks": 0 }`, or `DELETE /UserPlayedItems/{chapterId}`.
- Do not report reading through `/Sessions/Playing…`: Jellyfin marks a book finished when such a session stops.

### `GET web/locate/{id}`

For the hook in Jellyfin web ([below](#adafin-web)): where an item opens on the manhwa page. `{id}` is a chapter,
a series folder, any folder above them, or the library itself. `Cache-Control: private, no-cache`.

```json
{ "view": "chapter", "seriesId": "4f0c…", "chapterId": "77d2…" }
```

| `view` | Opens |
| --- | --- |
| `chapter` | The reader at that chapter, with its `seriesId` and `chapterId`. |
| `series` | The series page; `seriesId` is the folder. |
| `library` | The library view (the library itself, or a folder that holds series). |

**404** unless the item is in one of the admin's hook libraries (by library name, case ignored) and the caller can
see it, and while the hook or manhwa is off. **401** without a signed-in user.

## Adafin web

### The app

The Adafin app built for a browser, served at **`/adafin/web/app`** (below any base path) while
**Serve the Adafin app for browsers** is on. Off by default, and unfinished.

- **Files:** `GET /adafin/web/app/{path}` is **anonymous**: the files hold no data, and the app signs in by itself.
  A path without a file extension is an address inside the app and answers its page. Files with a hash in their name
  are cached for good, the others are `no-cache` with an `ETag`. Text is sent gzipped.
- **Base path:** the build is made for `/adafin/web/app`; below a base URL the plugin puts that in front of the
  address wherever a file names it.
- **Version:** `web-app.json` names the adafin-app commit. `python3 scripts/web_app.py build` builds and packs it
  into the plugin (needs git and Bun). A plugin built without it answers **404**.

- **Requests:** Seerr answers no page on another address, so the app reaches it through
  `/adafin/v1/seerr/api/v1/…`: the same paths and JSON as Seerr's own API, passed on to the admin's Seerr URL. Only
  for a signed-in Jellyfin user (**401** otherwise), only the calls the app makes (**404** for any other), and only
  while the app is on and a Seerr URL is set (**404**). Bodies are at most 64 KiB (**413**); **502** when Seerr does
  not answer, or answers with anything but JSON, as a gateway in front of it that wants extra headers does.
- **Seerr's session** stays in cookies of that route: `HttpOnly`, `SameSite=Strict`, `Secure` over HTTPS, and named
  after the Jellyfin user, so they are sent to Seerr for nobody else. A reloaded page is still signed in, and no
  password is kept. `DELETE /adafin/v1/seerr/session` drops them (**204**, anonymous: it only clears the caller's
  own cookies).

### The manhwa page

A manhwa page for browsers, served by the plugin at **`/adafin/web/manhwa/`** (below any base path; outside
`/adafin/v1/`, as it is a page and not a route of this contract). It reads the same api 2 documents as the app: a
library (Continue reading and every series), a series (where to resume and its chapters) and a vertical-scroll
reader. Switched on with manhwa.

- **Files:** `GET /adafin/web/manhwa/` and the files beside it (`app.js`, `app.css`, …) are **anonymous** (they
  hold no data), `Cache-Control: no-cache` with an `ETag` of their content. `/adafin/web/manhwa` redirects to the
  trailing slash. The page may only be framed by its own origin (`frame-ancestors 'self'`).
- **Views:** hash routes, so Back, reloads and links work under any base path: `#/` (library),
  `#/series/{seriesId}`, `#/series/{seriesId}/chapter/{chapterId}` (`?page={n}`, 0-based, opens at that page; without
  it, at the saved page).
- **Sign-in:** the page shares Jellyfin web's origin and reads the session Jellyfin web keeps in the browser
  (`localStorage.jellyfin_credentials`, the server matched by `System/Info/Public`). Data calls send that token.
  With no session, or on **401**, it opens Jellyfin web's sign-in and returns to the same view after it; once per
  browser session until a call works, then it asks instead.
- **Progress:** as [above](#progress), in order: the page a chapter opens at, the page while reading (debounced,
  and at once when the page is hidden or the chapter is left), and `Played` once the end of the chapter is in view
  after the user has read on (an end already in view on opening doesn't count).
- **Full screen:** a button on every view, where full screen is possible. In Jellyfin's apps it uses the app's own
  (`NativeShell.enableFullscreen()`, as Jellyfin web does for video): the iPhone app hides its tab bar and status
  bar, the Android app the system bars, and both may turn the screen sideways (Android always; iPhone while the
  app's Rotation Lock setting is on). It stays on across views and adds a history entry, so Back ends it in place
  before going anywhere; it ends when the page or panel closes. Elsewhere it is the browser's Fullscreen API, which
  the browser ends on Escape or Back. Where neither exists (Safari on iPhone) there is no button. The Android app
  has no button: its full screen always turns the screen sideways, and nothing in the page can keep it upright. In
  the iPhone app the first full screen shows a one-time hint to turn off Rotation Lock in the app's settings for
  portrait reading (the app offers the page no way to keep portrait).

### The hook

A thin script in Jellyfin web sends the admin's **hook libraries** to the page. It is separate from the page:
switched off, the page stays at its address and Jellyfin web is as shipped.

- **Page:** a GET of Jellyfin web's page (`…/web`, `…/web/`, `…/web/index.html`, below any base path) gets
  `<script defer data-adafin-hook src="../adafin/web/hook.js?v=…">` before `</head>`, from middleware ahead of
  Jellyfin's own. The URL is relative to the page, so it holds below a base path or behind a proxy that strips a
  prefix: `adafin/web/hook.js?v=…` for `…/web`, `../adafin/web/hook.js?v=…` for the other two. The page is then
  `Cache-Control: no-cache` without validators; anything else is left as Jellyfin serves it.
- **`GET /adafin/web/hook.js`:** **anonymous**, `no-cache` with an `ETag`. **404** while the hook is off.
- **Routes:** when Jellyfin web shows a library (`#/books?topParentId=`), a folder (`#/list?parentId=`) or an item
  (`#/details?id=`), the hook asks `web/locate/{id}` and, on a match, replaces that view with the page's.
- **Header:** for a user who can see a hook library (their `UserViews`, each Books view asked of `web/locate/{id}`),
  a **Manhwa** button (`menu_book`) before Search in the header Jellyfin web shows (its app bar, or the classic
  header) opens the page's library. Added again whenever Jellyfin web redraws its header. A failed check is asked
  again up to six times in about two and a half minutes.
- **Play:** it wraps Jellyfin web's `playbackManager.play`, found through webpack's chunk loader, so Read, Resume and
  Play on a matching chapter open the page's reader (play from the beginning opens at page 0).
- **Apps:** in the official apps and installed web apps the page opens in a full-screen frame over Jellyfin web,
  with a history entry so Back closes it. While it is open, the Android app's back button is a plain step back in
  history (the app would otherwise ask Jellyfin web's router, which quits the app on Jellyfin's home and loses track
  of steps inside the frame). The page's full screen goes through the hook, which turns the app's full screen off
  again when the frame closes or Jellyfin web unloads.
- On **404** or any failure, Jellyfin web goes on as before. "Open in Jellyfin" on the page sends a chapter back to
  Jellyfin web's own reader for that tab.

## Home feed

Home's **Continue** and **New for you** rows for the caller, merged on the server in the order the app merges them
on the device, in one request each instead of six Jellyfin calls and the manhwa library. Recently added stays with
the app. Routes are the capability's paths, resolved against the capabilities URL (`/adafin/v1/home/…`). Jellyfin's
normal authentication (**401** without it); every query runs as the caller, so library access and parental rules
are Jellyfin's own. Every route is **404** while the admin has Home switched off.

### `GET home/continue` and `GET home/new`

`Cache-Control: private, no-cache`. Optional query parameter `excludeLibraries`: comma-separated library ids (the
user's views, as `/UserViews` gives them) that the app hides, at most 100; **400** when any is not an id. Like the
app's own merge, it applies to New for you's episodes and leaves Continue alone. Send the same value to both feeds,
so they share their lookups. Both answer

```json
{
  "entries": [
    { "kind": "jellyfin", "item": { "Id": "…", "Name": "…", "UserData": { … }, … }, "nextUp": true,
      "activityAt": "2026-12-03T21:14:05.000Z" },
    { "kind": "jellyfin", "item": { … }, "play": { … }, "activityAt": "…", "newCount": 2, "newAt": "…" },
    { "kind": "manhwa", "series": { "id": "4f0c…", "title": "A Series", "resume": { … }, … },
      "activityAt": "…" }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `entries` | In display order, at most 20, one per title (a show, a film, a manhwa series). |
| `item`, `play` | Jellyfin `BaseItemDto`s exactly as Jellyfin's own API serializes them, built for the caller with `UserData`, one image of each of Primary, Backdrop and Thumb, and the `DateCreated` and `PrimaryImageAspectRatio` fields. `item` is the card; `play` is what Resume starts (absent in Continue, where it is `item`). |
| `nextUp` | `true` for an unstarted next episode (Jellyfin's Next Up). |
| `series` | A series exactly as `GET manhwa/library` has it ([above](#get-manhwalibrary)). Only while manhwa is switched on. |
| `activityAt` | The title's last activity: the item's last play; for a next up, the newest play of any episode of its show; for manhwa, `lastReadAt`. UTC, whole milliseconds. Absent when unknown. |
| `newCount`, `newAt` | New for you: units new to the caller, and when the newest arrived. |

**Continue:** movies and episodes in progress (Jellyfin's Resume, after the [Continue Watching
rule](#continue-watching-rule) when it is on), Next Up (unstarted next episodes of shows watched in the last 90 days)
and manhwa series with a chapter to resume, newest `activityAt` first; entries without one follow in Jellyfin's
order. A show's episode in progress wins over its next up. Titles the caller hid (below) are left out before the
limit.

**New for you:** episodes of followed shows (watched, with a next up, or marked favourite) added after the show was
last watched and within the last 30 days, one entry per show counting them; and manhwa series with `new` chapters.
Only followed shows are asked (up to 200 episodes across them), so a large import of another show never pushes
theirs out. Shows in a library kept out of "latest" in the user's Jellyfin settings, or named in `excludeLibraries`,
are left out.
Titles watched or read most recently first; a followed show never watched follows, newest arrival first. The card
is the show's new next up when it has one, else its newest arrival; `play` is the show's episode in progress, else
its next up, else the card.

The two feeds share one set of lookups for a moment, per caller and `excludeLibraries`: two seconds, dropped at
once when the caller's user data changes. Asking both at the same time costs one set of queries.

### `POST home/continue/hide`

Takes a title out of Continue on every device until there is new activity on it. **204** when kept; **400** for a
body that is not as below; **503** when the server's hide state could not be read at start.

```json
{ "titleKey": "jellyfin:4f0c…", "key": "jellyfin:continue:77d2…", "activityAt": "2026-12-03T21:14:05.000Z" }
```

| Field | Meaning |
| --- | --- |
| `titleKey` | `jellyfin:<id>` (the show's id for an episode, else the item's) or `manhwa:<seriesId>`. |
| `key` | The card's own key (the unit shown), at most 200 characters. |
| `activityAt` | The entry's `activityAt` when it was hidden. Optional. |

A hide covers an entry of the same title while the entry's `activityAt` is no later than the hide's `activityAt`
(else the time the server took the hide). An entry with no `activityAt` stays hidden while it shows the same unit.
Hiding a title again replaces its hide. Each user keeps the newest 200.

### `POST home/continue/unhide`

Puts a hidden title back (an undo): `{ "titleKey": "…" }`. **204** whether or not it was hidden; **400** for a bad
body.

For both, a body over 4 KiB (4,096 bytes) gets **400**.

Hides are kept per user in Jellyfin's data folder, in `data/adafin/home-hides.json` (not in Jellyfin's user data,
which has no per-title record of this kind).

## Continue Watching rule

Not a route. When the admin turns it on, Jellyfin's own Resume endpoints (`/UserItems/Resume` and the legacy
`/Users/{userId}/Items/Resume`), and Home's `continue`, leave out a new movie, or a new show's episode, until one
playback of it has had three minutes of observed play. An episode of a show the user is already watching (another
of its episodes played, or qualified, for that user) is not left out, at any progress. Pagination and
`TotalRecordCount` are computed after the filter. A show left out that way, with no episode played or qualified, is
left out of `/Shows/NextUp` (unless the request names a `seriesId`) and of Home's feeds as a next up as well. Saved
positions and watched state are never changed. Details: the [README](../README.md#continue-watching).

**One episode per show** (on by default, independent of the rule above): in the same Resume responses, of one
show's episodes only the one played last stays, in its show's first place; movies and everything else stay as they
are. It runs after the rule above, so a show's newest episode that doesn't qualify yet can't take its show's card
and then be left out (the show keeps its qualified episode). Like the manhwa rows below, it asks Jellyfin for the
whole row and applies `StartIndex`, `Limit` and `TotalRecordCount` after; any failure leaves Jellyfin's row.

## Manhwa home rows

Not a route. With manhwa on and **Show manhwa by series in Jellyfin's home rows** on (the default), Jellyfin's own
home rows treat the hook libraries' chapters as shows' episodes, for every client (Jellyfin web, the official apps,
other players):

- **Resume** (`/UserItems/Resume`, `/Users/{userId}/Items/Resume`): one card per series, the chapter api 2's
  `resume` gives (the rule the manhwa page and the app use): the chapter read last, or, when that one is finished,
  the next unread one (a card without progress). A series is in the row only while Jellyfin has one of its chapters
  in progress; when `resume` has none, its chapter in the row read last stays. The row is ordered newest first, a series
  at the time it was last read, as Jellyfin orders Resume. Jellyfin is asked for the whole row; `StartIndex`,
  `Limit` and `TotalRecordCount` are applied after. Everything else in the row is as Jellyfin has it.
- **Latest** (`/Items/Latest`, `/Users/{userId}/Items/Latest`) with a `ParentId` of a hook library the user can see,
  and `IncludeItemTypes` empty or with `Book` or `Folder`: the library's **series** (folders), newest first by their
  newest chapter, at most `Limit` (20 by default), with Jellyfin's `IsPlayed` and the user's "hide played in
  latest". Series are found from the library's newest 2,000 such chapters at most (Jellyfin keeps no newest-chapter
  date on a folder), so a series whose newest qualifying chapter is older than those is left out. The DTOs are
  Jellyfin's own for the query's `Fields`, image and user-data options.
- **User:** the signed-in user, or the `userId` asked for when it is theirs or the caller is an administrator, as
  Jellyfin decides it. A request for another user's row by anyone else goes to Jellyfin's own action untouched (which
  refuses it).
- Any other request, and any failure, is Jellyfin's response as it is. Chapters that are a series of their own (a
  CBZ at the library's root) stay as they are.

## Notifications

Phone notifications: new episodes and movies, new manhwa chapters, and requests. The plugin decides who hears of what
and sends through [Expo's push service](https://docs.expo.dev/push-notifications/sending-notifications/), which passes
messages on to Apple and Google, so titles leave the server. Off by default; every route but signing a phone out is
**404** while off.

Routes are under `/adafin/v1/notifications/` (the capability's `base`) and need Jellyfin's normal authentication.
Everything is the caller's own. **503** means the choice or phone could not be saved.

### What is sent, and when

- **A new episode** goes to people who favorited the show or are watching it (an episode played, or in Continue
  Watching by [its rule](../README.md#continue-watching)), and to people who asked for everything new.
- **A new movie** goes only to people who asked for everything new, off by default.
- **A new chapter** goes to people who have finished another chapter of the series and are not past the new one.
- **A request** goes to whoever made it, when it is ready, approved or declined.
- Nobody hears of a title they cannot open, or have already watched or read.
- New items wait until nothing was added for 3 minutes (15 at most), so metadata is there and a season is one message.
  A series just told about waits an hour before the next message. More than three shows, movies or manhwa series at
  once become one message.
- An item that returns within a week of being removed or told about (a better file, a drive that was away) is not new.
  Another version of a title that is already there is not new either.
- A request that is ready and the same title's arrival within 6 hours are told once.
- A phone signed out of Jellyfin in the dashboard, or whose app was removed, gets nothing more.

### `POST notifications/device`

`{ "token": "ExponentPushToken[…]", "deviceId": "…", "capabilities": { "channels": 1, "categories": 1 } }`, **204**.
Registers the phone for the caller, in place of anyone registered on it before. `deviceId` is the one the app signs in
to Jellyfin with; another one is **400**. `capabilities` says what the app has set up; without `channels` no Android
channel is named, without `categories` no buttons.

`DELETE notifications/device/{deviceId}` forgets it, **204** whether or not it was known. It works while notifications
are off.

### `GET notifications/mine`

The caller's choices, which follow the account on every phone. Every change below answers with the same document.

```json
{
  "pause": { "until": "2026-12-24T09:00:00Z" },
  "events": [{ "key": "itemAdded", "family": "new-content", "enabled": false }],
  "libraries": [{ "id": "…", "name": "Shows", "enabled": true }],
  "follow": { "favorites": true, "started": true },
  "mutedShows": [{ "id": "…", "name": "A Show" }]
}
```

| Field | Meaning |
| --- | --- |
| `pause` | `null` when not paused; without `until`, paused until turned back on. News during a pause is not kept. |
| `events` | Only those that can reach the caller: `itemAdded` (everything new), `chapterAdded` (with manhwa on) and `seerrRequests` (with a Seerr URL set). |
| `libraries` | The caller's movie and show libraries. Turned off, `itemAdded` skips them; followed shows still arrive. |
| `mutedShows` | Shows and manhwa series turned off. |

- `PUT notifications/mine`: `{ "events": { "itemAdded": true }, "mutedLibraries": ["…"], "follow": { "favorites": true, "started": true } }`.
  A missing field or event keeps its value; unknown events are ignored.
- `POST notifications/mine/pause`: `{ "hours": 8 }`, or `null` until turned back on. `DELETE` ends it.
- `POST notifications/mine/shows/{id}/mute`, and `DELETE`: one show or manhwa series.

### Messages

`data` says what a tap opens: `{ "type": "Movie", "id" }`, `{ "type": "Episode", "id"?, "seriesId", "seasonIndex"? }`
or `{ "type": "Chapter", "seriesId" }`; empty for a message about several titles. The Android channel is the family
(`new-content`, `requests`). The button category is `episode` (pause, turn this series off) for one series' news,
else `general` (pause).

### `POST notifications/requests`

For request services, with a **Jellyfin API key** or an administrator's token:

`{ "event": "MEDIA_AVAILABLE", "userId": "…", "title": "…", "mediaType": "movie", "itemId": "…" }`, **204**.

`event` is `MEDIA_AVAILABLE`, `MEDIA_APPROVED` or `MEDIA_DECLINED`; others are taken and ignored. `userId` is the
requester's Jellyfin id; without one nobody is told. `mediaType` is `movie`, `tv` or `manhwa`, and `itemId` the
movie or show in Jellyfin when it is there; for manhwa the series folder or any of its chapters.

**Seerr:** under Settings > Notifications > Webhook, set the URL to
`http://<jellyfin>:8096/adafin/v1/notifications/requests`, the authorization header to
`MediaBrowser Token="<a Jellyfin API key>"`, the types to Request Approved, Request Declined and Request Available,
and the payload to:

```json
{
  "event": "{{notification_type}}",
  "userId": "{{requestedBy_jellyfinUserId}}",
  "title": "{{subject}}",
  "mediaType": "{{media_type}}",
  "itemId": "{{media_jellyfinMediaId}}"
}
```

### `GET notifications/status`

For an administrator or API key: `{ "people", "devices", "accepted", "delivered", "failed", "lastError" }`. The counts
are since Jellyfin started; `delivered` means Apple or Google took the message, known about 15 minutes after sending.
