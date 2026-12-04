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
an object is ignored whole. A feature this plugin serves itself (today `seerr`) wins over an external entry of the
same name. The document is public: never put keys or tokens here.

## Continue Watching rule

Not a route. When the admin turns it on, Jellyfin's own Resume endpoints (`/UserItems/Resume` and the legacy
`/Users/{userId}/Items/Resume`) leave out a new movie or episode until one playback of it has had three minutes
of observed play. Pagination and `TotalRecordCount` are computed after the filter. Saved positions, watched state
and Next Up are never changed. Details: the [README](../README.md#continue-watching).
