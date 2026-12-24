# Adafin plugin for Jellyfin

Server features for the [Adafin app](https://github.com/adaresa/adafin-app). On a Jellyfin server without it, the app still plays video with the stock
API; the plugin adds what the app can only get from the server.

Jellyfin 12 or newer. Licence: [MPL-2.0](LICENSE).

## Features

Each has its own switch under **Dashboard > Plugins > Adafin**.

- **Capabilities** (on by default): `GET /adafin/v1/capabilities` tells the app what this server offers, including
  an optional Seerr URL and features served by other services. Contract: [docs/api.md](docs/api.md).
- **Continue Watching** (off by default): see below.
- **Manhwa** (off by default): see below.
- **Home** (off by default): Home's Continue and New for you rows in one request each, merged on the server for
  the caller, with "Remove from Continue" shared by every device. Includes manhwa when that is on, and follows the
  Continue Watching rule. Hides live in `data/adafin/home-hides.json`. Contract:
  [docs/api.md](docs/api.md#home-feed).
- **Notifications** (off by default): phone notifications for new episodes of shows people watch, new manhwa chapters
  they read, and their requests. Each person chooses what they get in the app. Titles pass through Expo's push service
  and Apple or Google. Phones and choices live in `data/adafin/notifications.json`. Rules, contract and the Seerr
  webhook: [docs/api.md](docs/api.md#notifications).

## Install

1. **Dashboard > Plugins > Repositories**, add
   `https://raw.githubusercontent.com/adaresa/jellyfin-plugin-adafin/main/manifest.json`.
2. **Catalog**, install **Adafin**, then restart Jellyfin.
3. **Dashboard > Plugins > Adafin**, switch on the features you want: all but the first are off after installing.

Starting without a server? [docs/server-setup.md](docs/server-setup.md) goes from an empty machine to all of it:
Jellyfin, HTTPS, the plugin, manhwa, requests and the app.

**By hand:** unzip a release's `adafin-<version>.zip` into a folder under Jellyfin's `plugins` directory and
restart. The zip's `meta.json` tells Jellyfin what the plugin is, so no repository is needed.

## Continue Watching

Turned on, a movie or the first episode of a show you aren't watching yet joins Continue Watching only after one
playback has had three minutes of observed play. Short tries and seeks to the middle don't count, and separate
tries don't add up. An episode of a show you are already watching joins at once, at any progress: finish one
episode, stop the next after thirty seconds, and the show stays in Continue Watching. "Already watching" means
another episode of that show is played, or joined Continue Watching, for you; another user's history doesn't count.

- It filters Jellyfin's Resume and Next Up API results and the app's Home Continue, so every client sees the same rule.
- Time counts from the clients' own progress reports: pauses, stalls, Jellyfin's extrapolated reports, big seeks
  and backward seeks add nothing, and fast playback still needs three real minutes.
- Unfinished items that already have a saved position are admitted at their next playback. Once admitted, an item
  stays admitted; a rewatch after finishing, or a manual reset, has to qualify again.
- Each user, device and browser tab has its own attempt. A restart loses only the attempt in progress.
- A new show tried for less than that stays out of Next Up too, where Jellyfin would offer its first episode whichever
  one was tried. A show's own page still offers it.
- Saved positions and watched state are never changed. If its state can't be read or written, the rule
  stands aside and logs a warning: nothing is hidden.
- State is one small file of per-user, per-item flags in Jellyfin's data folder: `data/adafin/continue-watching.json`.

Set **Dashboard > Playback > Resume > Minimum resume percentage** to 0, so Jellyfin keeps short sessions'
positions and the plugin alone decides when an item shows. Turning the rule off shows every entry again at once.

**One episode per show** (on by default, apart from the rule above) keeps a show to one card in Continue Watching:
the episode played last. Movies are untouched.

## Manhwa

Turned on, the app's Read tab reads comics and manhwa from Jellyfin **Books** libraries: one folder per series,
one CBZ per chapter (`ComicInfo.xml` optional). Library access and parental rules are Jellyfin's own, and reading
progress is Jellyfin's user data, shared with Jellyfin's web reader.

- Pages are served as JPEG tiles about one phone screen tall (720 × 1,600 for a typical strip), so the first page
  appears after a few hundred kilobytes instead of a whole multi-megabyte strip.
- Tiles are cut in the background when a chapter is added, while the cache has room, and otherwise on first read.
  They live in `data/adafin/manhwa-tiles`; the size bound (10 GiB by default) removes the chapters read least
  recently first. A replaced chapter file gets new tiles.
- Cutting uses Jellyfin's own image library, a few pages at a time (two by default, at most four), one page in
  memory each: about 40 MB for a typical strip, at most about 270 MB for the largest page allowed. Pages beyond
  the limits in the API docs are refused instead.

Contract: [docs/api.md](docs/api.md#manhwa-api-2).

### Adafin web

**Serve the Adafin app for browsers** (off by default, unfinished) puts the Adafin app at `/adafin/web/app` on the
Jellyfin server, with its own sign-in. Jellyfin web stays as it is.

Jellyfin web's own book reader fits each whole page to the screen's height, which leaves tall webtoon strips
unreadable. With manhwa on, the plugin serves a manhwa page at `/adafin/web/manhwa/` on the Jellyfin server: a
library with Continue reading, a page per series with its chapters, and a vertical-scroll reader. It works on
desktop and phone widths and needs no build step.

- It signs in with the Jellyfin web session already in the browser (same origin), and sends to Jellyfin web's
  sign-in when there is none.
- The reader opens at the saved page, loads tiles as they come near, saves the page while reading and when the
  tab is hidden or closed, marks the chapter read at its end and offers the next one. Back and Escape close it.
- Progress is the same Jellyfin user data the app and Jellyfin web's reader use. Nothing is reported as playback.
- A chapter it can't show offers Jellyfin web's own reader instead.

**Open manhwa from Jellyfin web** (on by default) adds a small script to Jellyfin web's page as Jellyfin serves it,
so opening a library named under **Libraries opened on the manhwa page** (`Manhwa` by default), one of its
series, or Read, Resume or Play on one of its chapters goes to the page. In the official apps, which show
Jellyfin web, the page opens over it and Back returns. Every other library is untouched. The web folder is never
written and no other plugin is needed; switching it off (or emptying the libraries) leaves Jellyfin web as shipped
on its next load, and the page stays at its address. If a Jellyfin web update hides what the script hooks, Jellyfin
web's own views open as before. The script also puts a **Manhwa** button in Jellyfin web's header for users who
can see one of those libraries.

**Show manhwa by series in Jellyfin's home rows** (on by default) makes those libraries' home rows read like shows
in every Jellyfin client: Continue Reading shows each series once, at the chapter the manhwa page continues it
from (the one read last, or the next after a finished one), and Recently Added
lists series instead of every new chapter.

Contract: [docs/api.md](docs/api.md#adafin-web).

## Develop

Needs the .NET 10 SDK.

```sh
dotnet test -c Release
python3 scripts/web_app.py build             # optional: the app for browsers, needs Bun
python3 scripts/release.py package 0.0.0.1   # dist/adafin-0.0.0.1.zip
```

`Jellyfin.Controller` is pinned to the oldest supported server (`Directory.Build.props`) and not shipped:
Jellyfin supplies it at runtime.

## Release

Run the **Release** workflow from `main` with a four-part version such as `1.0.0.0`. It tests, builds the zip,
tags and publishes a GitHub release, takes the MD5 of the zip the release serves, then commits the new entry
(URL, MD5, `targetAbi`) to `manifest.json` on `main`. Servers pick it up at their next catalog check.
