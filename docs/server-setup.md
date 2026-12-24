# Set up a server for Adafin

From nothing to a server the Adafin app can use in full. Only Jellyfin is required: each later step adds one thing
and can be skipped. If you already run Jellyfin 12 or newer, start at [step 2](#2-install-the-plugin).

You need a computer that stays on, with [Docker](https://docs.docker.com/engine/install/). To use it away from home
you also need a domain name pointing at it and ports 80 and 443 open.

## 1. Jellyfin

Make a folder with these two files. Replace `/path/to/media`, and both example names with your own.

`docker-compose.yml`:

```yaml
services:
  jellyfin:
    image: jellyfin/jellyfin:12.4
    restart: unless-stopped
    # Every port here is IPv4 only: Docker can pass IPv6 visitors on from a private address, and Jellyfin would
    # take them for your home network, which it trusts more.
    ports:
      - "0.0.0.0:8096:8096"
    volumes:
      - ./jellyfin/config:/config
      - ./jellyfin/cache:/cache
      - /path/to/media:/media

  # HTTPS for use away from home. Leave this service out on a home network only.
  caddy:
    image: caddy:2-alpine
    restart: unless-stopped
    ports:
      - "0.0.0.0:80:80"
      - "0.0.0.0:443:443"
    volumes:
      - ./Caddyfile:/etc/caddy/Caddyfile:ro
      - caddy_data:/data

  # Requests for new movies and shows. Leave this service out if you don't want them.
  seerr:
    image: ghcr.io/seerr-team/seerr:v3.5.2
    init: true
    restart: unless-stopped
    ports:
      - "127.0.0.1:5055:5055"
    volumes:
      - ./seerr:/app/config

volumes:
  caddy_data:

# A fixed range, so that Jellyfin can be told to trust Caddy (below).
networks:
  default:
    ipam:
      config:
        - subnet: 172.30.0.0/24
```

`Caddyfile` (it gets and renews the HTTPS certificates by itself):

```caddyfile
jellyfin.example.com {
	reverse_proxy jellyfin:8096
}

seerr.example.com {
	reverse_proxy seerr:5055
}
```

Seerr runs as user 1000, so give it its folder first; then start everything:

```sh
mkdir -p seerr && sudo chown 1000:1000 seerr
docker compose up -d
```

Open `http://<the computer's address>:8096`, follow Jellyfin's wizard, and add your movie and show libraries from
`/media`. Finish the wizard before you open the server to the internet: until then, anyone who reaches it can.

If you use Caddy, open **Dashboard > Networking**, put `172.30.0.0/24` in **Known proxies**, save and restart
Jellyfin. Without it, everyone who comes through Caddy looks like your home network to Jellyfin. For the same reason,
give your domain name only an IPv4 address (an A record, no AAAA record).

## 2. Install the plugin

1. In Jellyfin, open **Dashboard > Plugins > Repositories** and add
   `https://raw.githubusercontent.com/adaresa/jellyfin-plugin-adafin/main/manifest.json`.
2. In the **Catalog**, install **Adafin**.
3. Restart Jellyfin (**Dashboard > Restart**).

To check, open `<your server>/adafin/v1/capabilities` in a browser. It answers with a short document that names
the plugin and its version.

## 3. Switch on what you want

Only the first feature below is on after installing. The rest are under **Dashboard > Plugins > Adafin**:

| Switch | Turn it on for |
| --- | --- |
| Capabilities (already on) | The app finding the features below at all |
| Serve Home's feeds to the app | A faster Home, and Continue removals shared by every device |
| Send phone notifications | News of episodes, chapters and requests; titles pass through Expo and Apple or Google |
| Serve manhwa to the app | The Read tab ([step 4](#4-manhwa-and-comics)) |
| Require three minutes of playback | Keeping titles only tried out of Continue Watching, in every Jellyfin client |

With the last one, also set **Dashboard > Playback > Resume > Minimum resume percentage** to 0.

## 4. Manhwa and comics

1. Lay the files out as one folder per series and one CBZ per chapter:

   ```text
   /path/to/media/Manhwa/
     A Series/
       Chapter 001.cbz
       Chapter 002.cbz
   ```

2. In Jellyfin, add a library of type **Books** named `Manhwa` with the folder `/media/Manhwa`. If covers don't
   appear, check that **Comic Book Archive Cover Extractor** is on in the library's settings. A library with another
   name works in the app too; to open it on the plugin's web page as well, add its name to **Libraries opened on
   the manhwa page**.
3. Switch on **Serve manhwa to the app**.

The Read tab shows for everyone who can open that library.

## 5. Requests with Seerr

1. Open Seerr and sign in with your Jellyfin account. From inside the compose network, Jellyfin is
   `http://jellyfin:8096`. Seerr listens on the server itself only; without Caddy, change its port line to
   `"0.0.0.0:5055:5055"` to reach it from other devices.
2. Put Seerr's public address, such as `https://seerr.example.com`, in **Seerr URL** in the plugin's settings. The
   app then shows requests, and Seerr stays signed in with the Jellyfin account.
3. For a notification when a request is approved, declined or ready, add the webhook described in
   [the API document](api.md#post-notificationsrequests).

Seerr hands requests on to Radarr and Sonarr, which are set up in Seerr itself:
[Seerr's documentation](https://docs.seerr.dev).

## 6. The app

Open Adafin, enter your server's address (`https://jellyfin.example.com`, with `https://`) and sign in with your
Jellyfin account. The app reads what the server offers at sign-in and each time it is opened, so a feature switched
on later appears by itself. Getting or building the app: [adafin-app](https://github.com/adaresa/adafin-app).

## What isn't here

The app can also request new manhwa, through a separate service named `manhwaRequests` under **External features**.
That service is not published, so other servers don't show those requests. Everything else in the app works with
the steps above.
