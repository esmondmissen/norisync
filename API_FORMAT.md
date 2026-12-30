# Jellyfin.Plugin.NoriSync — API & MessagePack Format

Client-facing reference for every HTTP endpoint the plugin exposes, and the
exact shape of every MessagePack-serialized payload.

All routes are rooted at `/api/norisync`. Authentication uses standard Jellyfin
auth (`Authorization: MediaBrowser Token=...` or equivalent) unless marked
*anonymous*.

---

## 1. Content negotiation

Six endpoints return MessagePack when the client asks for it, JSON otherwise:

| Endpoint | MessagePack payload |
|----------|---------------------|
| `GET /api/norisync/changes` | `SyncAlbumsResponse` |
| `GET /api/norisync/albums` | `SyncAlbumsResponse` |
| `GET /api/norisync/playlists` | `SyncPlaylistsResponse` |
| `GET /api/norisync/playlists/changes` | `PlaylistChangesResponse` |
| `GET /api/norisync/waveform/changes` | `WaveformChangesResponse` |
| `GET /api/norisync/audio/{id}/info` | `AudioInfoDto` |

To request MessagePack send:

```
Accept: application/x-msgpack
```

The server responds with `Content-Type: application/x-msgpack` and a raw
MessagePack byte stream. Any other `Accept` value (including `*/*` and
`application/json`) yields JSON with the same logical shape.

All other endpoints are JSON-only.

---

## 2. MessagePack encoding rules

- Every DTO below is serialized with **keyed/array layout** (`[MessagePackObject]`
  with integer `[Key(N)]`). Clients must decode by **key index**, not by
  property name. Fields appear in key order; missing trailing fields may be
  omitted on the wire, so decoders should tolerate shorter arrays.
- `Guid` → 16-byte binary (MessagePack `bin` family).
- `DateTime` / `DateTimeOffset` → MessagePack `ext` timestamp type -1 (standard
  MessagePack timestamp extension).
- `float[]` → array of float32.
- `null` values serialize as MessagePack `nil`.
- String fields default to `""` when unset (never `null`) unless typed `string?`.
- List fields may be empty arrays; `IReadOnlyList<T>?` fields may be `nil`.

Adding new fields will always use a new higher key number. Existing key numbers
never change meaning — safe to ignore unknown trailing fields.

---

## 3. Endpoints

### 3.1 `GET /api/norisync/changes`

Paged change feed of albums/tracks/artists, plus tombstones for deletions.

Query parameters:

| Name | Type | Default | Notes |
|------|------|---------|-------|
| `since` | ISO 8601 string | — | Exclusive lower bound (cursor); omit for full snapshot. |
| `until` | ISO 8601 string | — | Inclusive upper bound. Fetch this once from `/timestamp` at the start of a paging session and reuse across pages so writes during paging don't leak in. Future timestamps are clamped to the current server time. |
| `startIndex` | int | `0` | Zero-based page offset. |
| `limit` | int | `50` | Max 200. |
| `libraryIds` | Guid (repeatable) | — | **Required.** Restrict results to albums/tracks in these libraries. Repeat the parameter for multiple ids. |

Response: `SyncAlbumsResponse` (see §4.1).

**Partial-track semantics.** Each `SyncAlbumDto` carries a `TracksArePartial` flag
(Key 9). When `true`, `Tracks` contains only the tracks that changed since the
client's cursor — clients must **merge** these into the album's existing track
list rather than replacing it. When `false`, `Tracks` is the full set for the
album (used when the album itself was added or modified at the album level, as
well as on `/albums`). `DeletedTrackIds` is unaffected by this flag.

**Tombstone lists are not paginated.** `DeletedAlbumIds`, `DeletedTrackIds` and
`DeletedArtistIds` are returned on *every* page of a `/changes` walk, while
`TotalCount` counts albums only. Each list holds an id once, and only items that
are still gone when the page is built: ids are derived from names and paths, so a
rescan can delete an item and re-create it under the same id. Collect the
tombstones across the walk and apply them after the last page, skipping any id
that a page of that walk delivered as a live album, track or artist.

**Artists.** `DeletedArtistIds` (Key 6) carries artists removed since the cursor.
Artists otherwise reach clients only as a side effect of an album that references
them, which by definition never happens once an artist is gone — so without this
list a deleted artist would linger in a client forever. Artist renames and
metadata edits arrive the same way: the changed artist appears in `Artists` even
when no album of theirs changed.

**Per-track cover art.** Each `SyncTrackDto` may carry a `CoverTag` (Key 12).
The plugin populates it only when the track has its own Primary image and that
image is genuinely distinct from the album's Primary (server-side dedup uses
path, BlurHash, and dimensions+mtime). When non-null, clients should render
per-track artwork via the standard Jellyfin endpoint
`/Items/{trackId}/Images/Primary?tag={CoverTag}`; when null, fall back to the
album's Primary image (fetched via the same endpoint against the album id).
This is what lets clients show the right cover for "albums" that are actually
folders of singles, where each track has its own embedded artwork — without
forcing extra requests for ordinary albums whose tracks share the album cover.

**Loudness.** Tracks and albums carry `NormalizationGain` (§4.2 key 11, §4.3 key
16): Jellyfin's own gain, in dB relative to −18 LUFS, by the rule its item DTO
uses — `-18 − LUFS` when the Audio Normalization task measured the item (only
libraries with *Enable LUFS scan*), else a `REPLAYGAIN_TRACK_GAIN` tag. That task
saves without raising Jellyfin's item events, so the plugin compares every
track's and album's gain with the one it last sent (when the task completes,
every 30 minutes while it runs, and at startup) and records a `Modified` change
for each that moved: a track arrives as a partial album, an album with its
tracks. The first comparison after upgrading counts every gain as moved, so a
client's existing cursor receives them all once — no full resync. A client that
predates the field reads past them, though, and isn't sent them again once it
learns the field; and v1.0.0.89 sent every album's gain as `nil` (it read pages'
albums from Jellyfin's item cache). Such a client catches up once from
`/loudness` (§3.2a), offered as the `"loudnessSnapshot"` feature.

Status codes: `200`, `400` (`libraryIds` missing), `403` (a requested library is
not visible to the caller), `404` (a requested id is not a library — most often a
`UserView` id was sent instead of the `CollectionFolder` id, which happens when
the library's content type is not set to Music), `410` (cursor too old — client
should resync from scratch), `503`.

Each of these is logged server-side with the offending library id, so a client
reporting an empty sync can be diagnosed from the Jellyfin log alone.

**Tracks with no album.** Jellyfin only creates a `MusicAlbum` entity for a
*folder* of audio files. Loose files at a library root — `Artist - Title.mp3`, as
produced by most playlist exporters — are `Audio` items with an album *tag* but
no album *entity*. Because this payload nests tracks inside albums, such tracks
are **not** returned by this API, and a library made up entirely of them syncs as
a `200` with `TotalCount: 0`. The server logs a warning naming the track count
when that happens. The fix is library-side: tag the files with an album, or
restructure into `Artist/Album/` folders, and rescan.

### 3.2 `GET /api/norisync/albums`

Full album snapshot (no cursor, no deletions).

Query parameters: `startIndex`, `limit`, `libraryIds` (same semantics as above; `libraryIds` is required).

Response: `SyncAlbumsResponse`. `DeletedAlbumIds` / `DeletedTrackIds` /
`DeletedArtistIds` are omitted or empty.

**This endpoint is purely additive — it can never tell you that an id is dead.**
Applying it to a non-empty local store leaves anything the server has since
dropped stranded there forever. Deletions travel only over `/changes`. A client
that falls back to a full sync (after a `410`, after re-picking a library, after
a reinstall) must therefore start from an empty local library, or reconcile
against the returned set afterwards.

**Ordering and scope.** Albums are ordered by `DateCreated` descending with the
album id as tiebreaker. The id tiebreaker matters: a library rescan stamps nearly
every album with the same `DateCreated`, and paging by offset over a non-unique
sort key can return one album on two pages while skipping another. Results are
also de-duplicated by id and re-checked against each album's collection folders,
so overlapping `libraryIds` and stale ancestor rows (left behind when a library's
root folder changes) cannot double-count. When that filter drops anything, the
server logs a warning naming the counts.

### 3.2a `GET /api/norisync/loudness`

Every album in the scope, in `/albums`' order and paging, with only its loudness:
what a client that read past the gains and peaks catches up from, once, without
walking the library or the waveform feed again. Offered while `/info` lists
`"loudnessSnapshot"` (§3.7). JSON, or MessagePack with `Accept: application/x-msgpack`.

| Name | Type | Default | Notes |
|------|------|---------|-------|
| `startIndex` | int | `0` | Zero-based album offset. |
| `limit` | int | `200` | Max 500. |
| `libraryIds` | Guid (repeatable) | — | **Required**, as `/albums` takes them. |

Response: `{ TotalCount, StartIndex, Albums: [{ Id, NormalizationGain, Tracks: [{ Id,
NormalizationGain, TruePeak, TruePeakVersion }] }] }` (MessagePack keys in that order,
from 0). The gains are `/albums`' (`null` = none, which clears a stored one); the peak
and its version are the waveform feed's (§4.9 keys 8–9), with no version for a track
with no measurement (not analysed yet, or its decode reported none): keep what's held.
Status codes as `/albums`.

### 3.3 `GET /api/norisync/playlists`

Paged playlist snapshot. Returns every audio playlist visible to the caller
(owned, public, and shared), not just the ones the caller owns. Each entry
carries the owner's identity and an `IsOwner` flag (see §4.6).

Query parameters: `startIndex` (default 0), `limit` (default 50, max 200),
`libraryIds` (Guid, repeatable, **optional**).

**Entry scoping.** When `libraryIds` is present, each playlist's `Tracks` is
restricted to audio items reachable through those libraries and `SortOrder` is
renumbered densely over what remains. Send the same ids you send to `/albums`
so the playlist feed can never name a track the album walk won't deliver —
without this, a playlist that references a track outside the synced libraries
carries an entry the client has no row for. A present-but-invalid scope fails
the same way as on `/albums` (`403` not visible, `404` not a library). Omitted
or empty means unscoped, which is what pre-scoping clients send and what older
plugin builds always returned. Which playlists are returned is never affected —
only their entries.

Response: `SyncPlaylistsResponse` (see §4.5).

### 3.3a `GET /api/norisync/playlists/changes`

Incremental playlist feed. Returns every audio playlist that changed since the
`since` cursor and is currently visible to the caller, each in full (same shape
as §3.3). Use `/playlists` once for the initial snapshot, then poll this feed
with the cursor thereafter.

The change log is global and per-playlist (one record per edit, no user
dimension); visibility is re-evaluated per caller at request time. So a public
playlist's edit reaches every user, a shared playlist's edit reaches only its
recipients, and a private playlist's edit reaches only its owner.

A changed playlist that is deleted, no longer an audio playlist, or no longer
visible to the caller (unshared or made private) is returned as a tombstone in
`DeletedPlaylistIds` so the client drops its local copy. This is the only way
access-loss is signalled — there is no separate "unshared" event.

Query parameters: `since` (ISO 8601, exclusive lower bound; omit for full
catch-up), `until` (ISO 8601, inclusive upper bound, clamped to now; fetch once
from `/timestamp` and reuse across pages), `startIndex` (default 0), `limit`
(default 50, max 200), `libraryIds` (Guid, repeatable, optional — same entry
scoping as §3.3; does not affect which playlists are returned or tombstoned).
`limit`/`startIndex` page only `Playlists`; `DeletedPlaylistIds` is returned in
full on every page.

A `since` older than the server's retention watermark returns `410 Gone` with
`{ Error: "cursor_expired", MinSafeSince, Message }` — discard the cursor and
re-snapshot via `/playlists`.

Response: `PlaylistChangesResponse` (see §4.5a).

### 3.4 `GET /api/norisync/waveform/changes`

Paged waveform feed. Each row carries the local waveform analysis blob and the
48-byte beat mix descriptor (§4.11) for one track. Clients sync this feed
separately from the main library so the per-track binary payloads stay off the
album/track changes endpoint.

Query parameters:

| Name | Type | Default | Notes |
|------|------|---------|-------|
| `since` | ISO 8601 string | — | Exclusive lower bound on `ProcessedAt`. |
| `until` | ISO 8601 string | — | Inclusive upper bound on `ProcessedAt`. Fetch from `/timestamp` once and reuse across pages for snapshot-isolated paging. Future timestamps are clamped to the current server time. |
| `startIndex` | int | `0` | Zero-based offset. |
| `limit` | int | `100` | Max 500. |
| `libraryIds` | Guid (repeatable) | — | **Required.** Restrict results to tracks reachable through these libraries. Repeat the parameter for multiple ids. |
| `omitUnchangedWaveforms` | bool | `false` | With `since`: a row whose waveform hasn't changed since `since` comes with `Waveform` `null` and `WaveformUnchanged` `true` (the client holds it from an earlier page). Off by default, for clients that read a `null` waveform as "none". |

Response: `WaveformChangesResponse` (see §4.8).

A row's `ProcessedAt` moves only when something in it changed: its waveform or
its version, its descriptor or the descriptor's wire version, its true peak, or
the libraries it's served under. Re-analysing a track to the same bytes (a new analyser
revision, a touched file) leaves it off the feed. A track is re-analysed when
an analyser version, its file's modified time or its file's size changed.

### 3.5 `GET /api/norisync/waveform/status`

JSON-only. Reports current waveform-analysis task progress, lifetime counters,
and the total row count.

Response shape:

```json
{
  "Current": { /* WaveformProgressSnapshot */ },
  "Lifetime": { "Processed": 0, "CountingSince": "2026-01-01T00:00:00Z" },
  "Library": { "Tracks": 0 }
}
```

`Library.Tracks` is the count of stored rows.

`WaveformProgressSnapshot` fields: `IsRunning` (bool), `StartedAt`
(DateTimeOffset?), `FinishedAt` (DateTimeOffset?), `Total` (int), `Seen` (int),
`Processed` (int), `Skipped` (int), `Failed` (int), `Percent` (double 0–100),
`Error` (string?).

### 3.6 `GET /api/norisync/timestamp`

JSON-only. Returns `{ "Timestamp": ..., "MinSafeSince": ... }`. `MinSafeSince`
is the oldest cursor value clients can still use without a full resync.

`Timestamp` is a cursor, not just the time: every change and waveform stamped at or
before it is already visible, and everything written later is stamped after it. Paging
with it as `until` and resuming from it as the next `since` therefore never skips a row.
Feed timestamps are strictly increasing, so a page's `LatestTimestamp` /
`LatestProcessedAt` is an equally safe `since`.

### 3.7 `GET /api/norisync/info`

JSON-only, **anonymous**. Returns `{ "Id": Guid, "Name": string, "Version": string,
"LidarrConfigured": bool, "AlbumRequestsBackend": "Lidarr" | "SoulSync" | null,
"TrackRequestsConfigured": bool, "RequestsAvailable": bool | null, "AudioMuseInstalled": bool, "AudioMuseEnabled": bool,
"AudioMuseVersion": string | null, "Features": string[] }`. Used for server discovery and
version negotiation. `Features` names the optional APIs this build offers, so a client checks
for one instead of comparing build numbers: `"playback"` (§3.20), `"loudness"`
(`NormalizationGain` on tracks and albums, reconciled as §3.1 describes; `TruePeak`
on waveform rows, §4.9; `LoudnessScanLibraryIds`, §3.10), `"loudnessSnapshot"`
(`/loudness`, §3.2a, and pages that read their albums from the database), `"userAccess"`
(§3.23, and the access fields of §3.10), `"libraryAdds"` (§3.24).
Older builds send no `Features`; read its absence as none.
`LidarrConfigured` is `true` when **album requests** are available on either backend (named
for Lidarr, the first): Lidarr's URL and key are set, or SoulSync's are with its
Lidarr-compatible API on (`SoulSyncAlbumsEnabled`) — *and* the calling user may request albums
(§3.23: what an administrator set for them, else `LidarrRequireAdmin`'s default; an
administrator always may). Anonymous callers see `false` unless `LidarrRequireAdmin` is off. `AlbumRequestsBackend` names the backend new album requests go to
(§3.16), `null` whenever `LidarrConfigured` is false; older builds send none (read it as
`"Lidarr"`). `TrackRequestsConfigured` is `true` when **song requests** (§3.21) are
available: SoulSync's URL and key are set, and the caller may request songs (§3.23).
`RequestsAvailable` says whether either kind is set up at all, whatever the caller may do, so a
user who may no longer request still lists and cancels their own requests; `null` for an
anonymous caller and from builds without `"userAccess"`.
`AudioMuseInstalled` is `true` when the third-party AudioMuse AI plugin
(matched by manifest GUID `e3831be1-c025-4ebc-bc79-121ad0dfc4e1`) is present on the server;
`AudioMuseEnabled` additionally requires it to be enabled and supported, and
`AudioMuseVersion` carries its version (or `null` when not installed).

### 3.8 `GET /api/norisync/status`

JSON-only. Returns `{ "TotalTrackedChanges": int, "LatestTimestamp":
DateTimeOffset?, "MinSafeSince": DateTimeOffset?, "IsActive": bool }`.

### 3.9 `POST /api/norisync/sync-ack?timestamp=<iso>`

JSON-only. Records that the calling instance has synced up through `timestamp`.
Returns `204`.

### 3.10 `GET /api/norisync/user/settings`

JSON-only. Returns the calling user's NoriSync-relevant settings, derived from
their Jellyfin permissions.

Response shape:

```json
{
  "AllowDownloads": true,
  "LoudnessScanLibraryIds": ["3c1f…"],
  "AllowExplicit": false,
  "ApprovedExplicitTrackIds": ["9a2e…"],
  "MayRequestAlbums": true,
  "MayRequestSongs": false
}
```

| Field | Type | Source |
|-------|------|--------|
| `AllowDownloads` | bool | `PermissionKind.EnableContentDownloading` on the user. |
| `LoudnessScanLibraryIds` | Guid[] | The libraries (collection folders) visible to the user whose *Enable LUFS scan* option is on: the ones Jellyfin's Audio Normalization task measures. Absent from builds without `"loudness"`. |
| `AllowExplicit` | bool | Whether the user may see and play explicit tracks (§3.23). The client enforces it: every track still syncs with its `Explicit` flag. Absent from builds without `"userAccess"` (read as `true`). |
| `ApprovedExplicitTrackIds` | Guid[] | The explicit tracks an administrator approved for everyone without explicit access; empty when `AllowExplicit` is `true`. |
| `MayRequestAlbums` / `MayRequestSongs` | bool | Whether the user may request albums / songs (§3.23), whether or not that kind is set up. |

New fields will be added with the same additive rules as the MessagePack DTOs —
clients should ignore unknown JSON properties. Returns `403` if the request
isn't tied to a Jellyfin user.

### 3.11 `POST /api/norisync/reset`

JSON-only, admin only. Clears tracked changes. Returns `204`.

### 3.12 `GET /api/norisync/instances`

JSON-only, admin only. Returns `{ "Instances": [AppInstance, ...] }`.

### 3.13 `DELETE /api/norisync/instances/{userId:guid}/{deviceId}`

JSON-only, admin only. Returns `204`.

### 3.14 `POST /api/norisync/playlists/{playlistId}/image/primary`

Raw binary upload. Request `Content-Type: image/*`, body is the image bytes.
Caller must be the playlist owner or an admin. Returns `204`. A plain image is not a
designed cover, so any stored design for the playlist (§3.14a) is dropped.

### 3.14a `POST /api/norisync/playlists/{playlistId}/cover`

A cover made in Nori's cover designer: the baked image and the design it was baked from,
in one `multipart/form-data` request so the two can never describe different covers.
Parts: `image` (a file part with an `image/*` Content-Type) and `design` (a field holding
a JSON object, at most 32 768 characters; opaque to the server). Same access rule as
§3.14. Returns `204`; `400` for a missing/invalid part. Clients fall back to §3.14 on a
`404` (an older plugin).

The design is stored against the identity of the primary image just saved (its path and
modification time) and is served only while the playlist still shows that image — a cover
changed in the web UI, by another client, or through §3.14 stops it being served.

### 3.14b `GET /api/norisync/playlists/cover-designs`

JSON-only. The designs of every audio playlist the caller can see (`Playlist.IsVisible`,
as the playlist feeds) whose cover is still the designed image:

```json
{ "Designs": [ { "PlaylistId": "…", "ImageTag": "…", "Design": "{…}" } ] }
```

`ImageTag` is the primary image's cache tag — the same value as `ImageTags.Primary` on the
playlist's `/Items` row. `Design` is the uploaded document as a string. Sends a strong
`ETag` and answers a matching `If-None-Match` with `304`. Rows for deleted playlists are
removed by the orphan prune task.

### 3.15 `GET /api/norisync/audio/{id}/info`

Exact, server-derived decode metadata for a single audio track, so the client can do precise
end-of-file detection and gapless playback instead of approximating the playable length from
`RunTimeTicks` (a metadata-rounded duration that over-reports the real sample count). The server
combines `ffprobe` with container-specific header parsing: the exact bits come from the
`iTunSMPB` tag (MP4/AAC/ALAC), the Xing/LAME header (MP3), or the stream's own sample count
(lossless). MessagePack (`AudioInfoDto`, §4.12) or JSON.

Caller must be able to see the item (standard Jellyfin visibility). Results are cached
server-side and invalidated by the source file's mtime. Status codes:

- `200` — info returned.
- `403` — no/unknown user, or the track is not visible to the caller.
- `404` — id is not an audio item, or the track has no readable local file.
- `422` — the file could not be probed.
- `503` — plugin not initialised.

When the cheap header parse yields no exact count, the server falls back to a full decode
(`ffprobe -count_samples`), which is still exact — so `totalFramesExact` is `true` in essentially
all cases. It is `false` only when even a full decode fails (corrupt or non-local stream), in
which case `totalFrames` is `round(duration × sampleRate)` and clients should not treat it as a
hard EOF boundary.

### 3.16 Lidarr proxy `/api/norisync/lidarr/*`

JSON-only. Proxies a curated subset of [Lidarr's v1 API](https://lidarr.audio/docs/api/);
the Lidarr API key is held server-side and never exposed to clients.

**Two album backends.** The same routes run against Lidarr or against SoulSync's
Lidarr-compatible API (`{SoulSyncBaseUrl}/lidarr/api/v1`, off in SoulSync by default; the
plugin uses it only once the config page's check found it, `SoulSyncAlbumsEnabled`). A new
album request goes to the only backend set up, or to `AlbumRequestBackend` (admin's choice,
default `Lidarr`) when both are. Routes acting on a request already made (`/search`,
`/releases`, `/releases/grab`, `DELETE /requests/…`) use the backend holding the caller's
request, so switching leaves earlier requests where they went. Album ids are the backend's own,
so each backend has its own store (`requests.db`, `soulsync-requests.db`) and every
`RequestRecord` names its `Backend`. On SoulSync:

- an `AlbumSearch` puts the album's tracks on SoulSync's wishlist, which retries them itself:
  the schedule searches at once (SoulSync reads the tracklist from MusicBrainz when it
  searches, so there are no releases to wait for), reads "N tracks queued" as `Grabbed`
  (N > 0) and then searches no more;
- the root folder and profiles are SoulSync's own (the first of each), no setup asked;
- `/albums/{mbid}/releases` and `/releases/grab` answer **`501`**
  `{ Error, Code: "interactive_search_unsupported" }` (SoulSync has no release list);
- `/albums/{mbid}/tracks` always comes from MusicBrainz (SoulSync's `track?albumId=` is
  empty);
- its queue is always empty, so `Status` comes from SoulSync's download tasks for the album's
  tracks (matched by album and artist name): `Downloading` with the mean progress of those
  downloading, `Importing` while one is post-processed, else `Pending`. Most routes return
pass-through Lidarr JSON. Auth requires a valid Jellyfin token on every route. Per-route
gating: **any auth** = any authenticated Jellyfin user; **request-gated** = admin when
`LidarrRequireAdmin` is `true`, otherwise any auth; **admin** = always admin-only.

| Method | Route | Description | Gate |
|--------|-------|-------------|------|
| GET | `/search?term=...` | Combined artist/album search. | any auth |
| GET | `/artists/{mbid}/albums` | Normalized discography for an artist. Falls back to MusicBrainz when the artist is not in Lidarr (cached 24h). Response: `{ "source": "library" \| "discovery", "albums": [...] }`. 404 only when the artist is unknown to MusicBrainz. | any auth |
| GET | `/artists/{mbid}/monitoring` | Whether Lidarr follows the artist: `{ "InLidarr": bool, "Monitored": bool, "MonitorNewItems": "all" \| "none" \| "new" \| null }`. `400` unless `mbid` is a GUID. | any auth |
| PUT | `/artists/{mbid}/monitoring` | Changes it. Body `{ "Monitored": bool?, "MonitorNewItems": "all" \| "none" \| "new"? }`; a field left out stays as it is. Goes through Lidarr's `PUT artist/editor`, which never touches the artist's albums' own monitored flags (unmonitoring stops RSS for them; it doesn't unmonitor them). `Monitored: true` for an artist **not in Lidarr** adds it with the configured root folder and profiles, following only future releases (`addOptions.monitor: "future"`, `MonitorNewItems` default `"new"`, no search) — every album already out stays unmonitored, except ones MusicBrainz has no release date for. Returns the state afterwards. | request-gated |
| GET | `/albums/{mbid}/tracks` | Normalized tracklist for an album. Falls back to MusicBrainz metadata when the album is not yet in Lidarr — clients can preview tracks before requesting. Response: `{ "source": "library" \| "discovery", "tracks": [...] }`. Each track carries its `recordingMbid` (Lidarr's `foreignRecordingId`, or MusicBrainz's recording), which a song request (§3.21) takes. Answers from MusicBrainz alone when only song requests are set up. 404 only when the release-group is unknown to MusicBrainz. | any auth |
| GET | `/covers/artist/{mbid}` | Streams the artist's poster image. Resolved via Lidarr lookup, cached for 60 min. | any auth |
| GET | `/covers/release-group/{rgid}` | Streams the album cover. Same resolution path as the artist cover. | any auth |
| POST | `/albums/{mbid}/request` | Adds the album to Lidarr using configured defaults (root folder, quality profile, metadata profile), monitored, inserts a tracking row and starts its **search schedule** (see below) — it does not search itself. A **new** artist is created monitored with only this album monitored (`addOptions.albumsToMonitor`, `monitorNewItems: "none"`); an **existing** artist keeps its own monitoring. If Lidarr reports the album has already been added, the endpoint monitors it, upserts the row and restarts the schedule (searching at once if its releases are loaded). The response is the same `RequestRecord` shape (200) in either case (same shape as a row in `GET /requests` — see below). | request-gated |
| POST | `/albums/{mbid}/search` | "Search Again": restarts the album's search schedule (a fresh 14-day window) and searches at once if Lidarr has its releases. Tracks the album for the caller if they had no row. Returns the caller's `RequestRecord`. `409` (`album_not_in_lidarr`) if the album isn't in Lidarr. | request-gated |
| GET | `/albums/{mbid}/releases` | Interactive (manual) search — Lidarr's release candidates for the album (`GET /release?albumId=`), queried live from every indexer (up to 3 min), in Lidarr's ranking, as `ReleaseCandidate`s (see below). Requires the album to already exist in Lidarr; otherwise `409` with `{ Error, Code: "album_not_in_lidarr" }`. | request-gated |
| POST | `/albums/{mbid}/releases/grab` | Grabs one candidate and sends it to the download client (`POST /release`, naming the album and artist so a result Lidarr couldn't match by title can still be taken). Body `{ "guid": <string>, "indexerId": <int> }`, copied from a candidate. Monitors the album (the artist keeps its own setting), upserts a tracking row, holds the search schedule for 6 h, and returns the `RequestRecord` (200). `409` if the album isn't in Lidarr; `410` with `Code: "release_expired"` once Lidarr has dropped the search's results (kept 30 min) — search again. | request-gated |
| GET | `/requests` | Caller's tracked requests, both backends'. Admins can pass `?all=true` to see every user, or `?userId=<guid>` to filter to one. Response is an array of `RequestRecord` (see below). | any auth |
| GET | `/queue` | Lidarr download queue. Non-admins get the queue filtered to records whose `albumId` matches one of their tracked requests; admins see Lidarr's response unchanged. | any auth |
| DELETE | `/requests/{lidarrAlbumId}?backend=Lidarr\|SoulSync` | Unmonitors the album on its backend (best effort) and removes the tracking row(s). `backend` is the record's `Backend`; without it (older apps) the store holding that id for the caller is used, the active backend's first. Non-admins can only cancel their own rows. Returns `204`. | owner or admin |
| GET | `/rootfolders` | Lidarr `GET /rootfolder`. Used by the plugin config UI. | **admin** |
| GET | `/qualityprofiles` | Lidarr `GET /qualityprofile`. | **admin** |
| GET | `/metadataprofiles` | Lidarr `GET /metadataprofile`. | **admin** |
| POST | `/probe` | Tries an **unsaved** Lidarr URL and key, so the plugin config UI can fill its dropdowns while the admin types. Body `{ "BaseUrl": <string>, "ApiKey": <string> }`. Always `200` with `{ "Status", "Message", "Version", "RootFolders", "QualityProfiles", "MetadataProfiles" }`; each list entry is `{ "Value", "Label" }` (folder path, or profile id as a string). `Status` is one of `Connected`, `InvalidUrl`, `MissingApiKey`, `Unreachable`, `TimedOut` (10 s), `Unauthorized`, `NotLidarr`, `UnexpectedResponse`; lists are empty unless `Connected`. Upstream error bodies are never passed through. | **admin** |

**Album shape (from `GET /artists/{mbid}/albums`):**

```json
{
  "source": "library" | "discovery",
  "albums": [
    {
      "mbid": "<release-group-mbid>",
      "title": "<string>",
      "albumType": "Album" | "EP" | "Single" | "Other" | null,
      "secondaryTypes": ["Compilation", ...] | null,
      "releaseYear": <int> | null,
      "inLibrary": <bool>
    }
  ]
}
```

`source` mirrors the tracks endpoint: `library` is authoritative Lidarr data (`inLibrary`
is always `true`); `discovery` is from MusicBrainz (`inLibrary` always `false`). Clients
can use `albumType` and `secondaryTypes` to bucket the discography into albums / EPs /
singles / compilations / live, etc.

**Track shape (from `GET /albums/{mbid}/tracks`):**

```json
{
  "source": "library" | "discovery",
  "tracks": [
    {
      "title": "<string>",
      "recordingMbid": "<recording-mbid>" | null,
      "trackNumber": <int> | null,
      "discNumber": <int> | null,
      "duration": <int milliseconds> | null,
      "hasFile": <bool>
    }
  ]
}
```

`source` tells the client whether the data came from Lidarr's library (`library`,
authoritative — `hasFile` may be `true`) or from a MusicBrainz lookup before the album is
imported (`discovery` — `hasFile` is always `false`).

**`RequestRecord` shape (from `GET /requests`):**

```json
{
  "Backend": "Lidarr" | "SoulSync",
  "JellyfinUserId": "<guid>",
  "LidarrAlbumId": <int>,
  "AlbumMbid": "<release-group-mbid>",
  "AlbumTitle": "<string>",
  "ArtistName": "<string>",
  "SubmittedAt": "<iso8601>",
  "Status": "Pending" | "Downloading" | "Importing" | "Failed" | "Stalled",
  "StatusUpdatedAt": "<iso8601>",
  "DownloadProgress": <0..1> | null,
  "LastError": "<string>" | null,
  "SearchState": "AwaitingMetadata" | "Searching" | "NothingFound" | "Grabbed" | null,
  "SearchAttempts": <int> | null,
  "LastSearchedAt": "<iso8601>" | null,
  "NextSearchAt": "<iso8601>" | null,
  "LastSearchMessage": "<string>" | null
}
```

The `Search*` fields are the album's search schedule (shared by every user who requested
it); null before the first sweep reaches it. They sit beside `Status`, never as new `Status`
values: clients decode `Status` strictly.

Status meanings:

- `Pending` — submitted to Lidarr, no download in flight yet. `SearchState` says why.
- `Downloading` — release grabbed, transfer in progress. `DownloadProgress` is populated.
- `Importing` — download finished, Lidarr is moving files into the library.
- `Failed` — Lidarr or the download client gave up. Will not retry without user action.
- `Stalled` — download finished but Lidarr can't import without human action — most often "unable to map tracks", missing audio files, or manual import required. Lidarr's UI shows these as a yellow warning. `LastError` carries the reason from Lidarr's `statusMessages`. This is distinct from `Failed`: nothing is broken, but the user (or admin) needs to resolve it in Lidarr before the album will progress.

Rows are removed automatically when the album finishes importing into Lidarr (the
scheduled task **NoriSync: Sync Lidarr Request Status** runs every minute) — Lidarr is
the source of truth from import onward. There is no `Imported` status on the wire.

**Search schedule.** The plugin searches requested albums itself rather than relying on
Lidarr's `searchForNewAlbum`, which never runs for a newly created artist. A search sent
before Lidarr has loaded the album's releases (an artist refresh that runs after the add,
one album at a time) rejects every sized result ("Album duration is 0") yet completes
"successfully", and Lidarr never searches a miss again — RSS only sees new uploads, and only
for monitored artists. So every minute, for each tracked album neither in Lidarr's queue
nor fully imported, the **Sync Lidarr Request Status** task:

- `AwaitingMetadata` — waits until a release has a duration (or 1 h has passed, so an
  album without durations is still searched);
- `Searching` — has queued `AlbumSearch` and reads the command back
  (`"Album search completed. N reports downloaded."`; a failed or purged command counts as
  nothing found);
- `NothingFound` / `Grabbed` — schedules the next search 15 min, 1 h, 6 h, then every 24 h
  after the last, until 14 days after the request (or the last "Search Again");
  `NextSearchAt` is null once the window has passed. A download in progress stops it.

At most 5 searches go out per sweep, so a backlog doesn't hit every indexer at once.
`AlbumSearch` ignores monitoring, so an album whose artist is unmonitored is still searched.

**Interactive search & grab (`/albums/{mbid}/releases` + `/releases/grab`).**

Interactive search is the manual alternative to `POST /albums/{mbid}/request`: instead of
letting Lidarr auto-pick a release, the client lists the actual indexer candidates and grabs
one explicitly. It only works once the album is in Lidarr (it searches by Lidarr's internal
album id), so the typical flow is: `POST /albums/{mbid}/request` (or otherwise add the album)
→ `GET /albums/{mbid}/releases` to list candidates → `POST /albums/{mbid}/releases/grab` with
the chosen candidate's `guid` + `indexerId`. Both endpoints return `409` with
`{ Error, Code: "album_not_in_lidarr" }` when the album isn't in Lidarr yet.

`GET /albums/{mbid}/releases` returns an array of:

```json
{
  "Guid": "<string>", "IndexerId": <int>, "Indexer": "<string>" | null,
  "Title": "<string>", "Size": <bytes> | null, "Quality": "FLAC" | null,
  "Protocol": "torrent" | "usenet" | null, "Seeders": <int> | null, "Leechers": <int> | null,
  "AgeHours": <number> | null, "ReleaseGroup": "<string>" | null,
  "Approved": bool, "TemporarilyRejected": bool, "Rejected": bool, "Rejections": ["<reason>", ...]
}
```

Lidarr's `downloadUrl`, `magnetUrl`, `infoUrl` and `commentUrl` are never passed on: indexers
put their API key in them. `Rejections` are Lidarr's reasons it would skip a candidate on its
own; a rejected candidate can still be grabbed. The client copies `Guid` + `IndexerId` from
the chosen entry into the grab body. A successful grab monitors the album
and upserts a `RequestRecord` (status `Pending`), so the download then flows through
`GET /requests` and `GET /queue` exactly like an auto-request; the **Sync Lidarr Request
Status** task advances the status from there.

### 3.17 Animated artwork `/api/norisync/artwork/*`

Stores and serves **animated artwork** — short looping videos (MP4, typically an H.264/HEVC clip
a few seconds long) — for music albums and artists. A companion app uploads the loops with
administrator credentials; clients fetch them for now-playing / hero surfaces where a static cover
would otherwise sit.

**Why a plugin route instead of the stock image endpoint.** Jellyfin's native
`/Items/{id}/Images/*` pipeline runs every request through its image processor, which flattens an
animated source to a single static frame. These endpoints instead stream the raw file with HTTP
range support, so the animation survives and a video player can start/loop before the whole file
is downloaded. The item's real static Primary image is left untouched and remains the poster-frame
fallback.

**Image slots.** `imageType` is one of `Primary`, `Tall`, `Backdrop`, `Logo`, `Thumb`
(case-insensitive; normalized to these canonical names).

**Album shapes.** An album carries two loops: a **square** one in `Primary` (1:1, matching the
cover) and a **portrait** one in `Tall` (e.g. 3:4 or 9:16, for full-bleed now-playing surfaces).
They are independent slots — fetch whichever fits the surface being drawn, and fall back to the
other, then to the static cover, when a `404` comes back.

**Falling back in one request.** `?fallback=<imageType>` makes the serve endpoint try the requested
slot first and stream the named one when it is empty:

```
GET /api/norisync/artwork/{albumId}/Tall?fallback=Primary
```

That returns the tall loop when there is one and the square loop otherwise, so a player that can
only be handed a URL (AVPlayer) never has to probe for a `404` first. Every serve response — with
or without a fallback — carries `X-NoriSync-Artwork-Slot: Primary|Tall|…` naming the slot actually
streamed, so the client knows whether to fill or letterbox before the first frame draws. Both slots
`404` ⇒ `404`, as before. An unknown fallback slot is a `400`. Caching stays correct: the `ETag` is
the SHA-256 of whatever was served, so once a tall loop is uploaded the next `If-None-Match`
revalidation returns `200` with the tall bytes instead of `304`. Omit the parameter when you
specifically need to know whether a *tall* loop exists — a client that syncs its own state is
better served by one `GET /artwork/{itemId}`, which lists every slot and tag at once.

Shape is advisory, never enforced: an
upload whose aspect ratio doesn't match its slot is still stored, with an `aspect_not_tall` or
`aspect_not_square` warning in the response. Albums stored before the `Tall` slot existed were
migrated by aspect ratio on first start after the upgrade — a portrait loop in an album's
`Primary` (or `Backdrop`) slot was moved to `Tall`, so a client that cached the old URL sees a
`404` there and should re-probe both slots.

**Discovery.** The sync feed carries **no** flag for which items have animated artwork — the set is
small and curated, so the client learns it lazily rather than paying for a property on every album
and artist. Two options: fetch a slot directly and treat `404` as "no loop, use the static image"
(a `HEAD` works too and skips the body), or call `GET /api/norisync/artwork/{itemId}` once to list
every slot an item has. Change detection is handled by HTTP caching: the serve endpoint returns an
`ETag` (the asset's SHA-256), so a client holding a cached loop revalidates with `If-None-Match` and
gets `304` until the bytes change. The serve endpoint checks the artwork store before the item
visibility lookup, so the common "no loop here" probe is a cheap indexed 404.

**Quality.** One master is stored per slot, at whatever resolution it was uploaded or backfilled
at. By default a request serves the server's configured **quality target**
(`AnimatedArtworkTargetResolution`, default `1080`): a master above it is transcoded down to that
size on first request and cached, so admins choose one quality and the master keeps its full
resolution on disk. A client can override with `?quality=` — either a pixel size (a phone that
wants less than the tablet-sized default) or `original` for the stored master untouched. An
explicit `quality` wins over the server default, in either direction — the server setting is a
default, not a ceiling:

```
GET /api/norisync/artwork/{albumId}/Tall?quality=720
GET /api/norisync/artwork/{albumId}/Tall?quality=original
```

**A quality number is the video's short side**, exactly as `1080p` is — and because that reading
holds in both orientations, one number describes every slot without the client knowing the shape:

| Master | `?quality=1080` yields |
|---|---|
| 2048×2048 (square cover) | 1080×1080 |
| 2048×2732 (tall cover, 3:4) | 1080×1440 |
| 3840×2160 (artist loop, 16:9) | 1920×1080 |

The size is **rounded up to a fixed ladder** — `480, 720, 1080, 1440, 2160` — and that rendition is
cut from the master by one ffmpeg pass the first time it is asked for, then cached on disk, with a
bitrate ceiling derived from the step (roughly `4500/6500/11500/17500/30000` kbps respectively; the
ceilings allow for the widest shape at each step, and CRF does the real work).
Every request after that, including the range requests a player issues while playing, is served
from the cached file, so `Range` and `ETag` work exactly as they do for the master. Arbitrary pixel
values are deliberately not honoured: a derivative is a transcode plus a file, and quantizing keeps
the cache from growing one entry per screen size in the wild.

`X-NoriSync-Artwork-Size` on every serve response gives the dimensions actually streamed, as
`WIDTHxHEIGHT` — a rectangle rather than a single number, since no one number describes both a
1080×1440 cover and a 1920×1080 artist loop. It reports the master's own size — not the requested
one — whenever the request is at or above the master or the rendition could not be produced, and is
omitted entirely when the dimensions are unknown; a client always gets playable bytes, at worst
more pixels than it asked for. Renditions are never upscaled, and are dropped whenever their master
is replaced or deleted. Each carries its own `ETag`, so a client caching one size is unaffected by
another.

`GET /artwork/{itemId}` reports `AvailableQualities` per slot — the ladder steps below that
master's short side — so a client picks from what the server will actually produce rather than
hard-coding the ladder.

**Client playback.** For a native iOS client, load the serve URL into an `AVURLAsset`; faststart
(`moov` at front) lets AVPlayer begin before the file fully lands. Because AVPlayer can set request
headers, pass the Jellyfin token via the standard `Authorization` header; for players that can't set
headers, append `?ApiKey=<token>`. Not the lowercase `api_key`: Jellyfin only honours that when `EnableLegacyAuthorization` is on, which is off by default on newer servers.

| Method | Route | Description | Gate |
|--------|-------|-------------|------|
| POST | `/artwork/{itemId}/{imageType}` | Upload/replace the loop for one slot. Raw video body; `Content-Type` must be `video/mp4`, `video/quicktime`, or `video/webm`. Server validates with ffprobe (must be an MP4-family/WebM container with a video stream) and stores it at full quality exactly as uploaded (see **Faststart remux** below). Returns `200` with the asset metadata (below). | **admin** |
| DELETE | `/artwork/{itemId}/{imageType}` | Remove the loop for one slot. Idempotent — `204` whether or not one existed. | **admin** |
| GET / HEAD | `/artwork/{itemId}/{imageType}` | Stream the loop. Honours `Range` (`206`) and `If-None-Match` (`304`); `ETag` is the asset's SHA-256. Add `?fallback=<imageType>` to serve a second slot when the requested one is empty (see **Album shapes**), and `?quality=<px|original>` to override the served quality (see **Quality**). Caller must be able to see the item. | any auth (item-visible) |
| GET | `/artwork/{itemId}` | List the stored slots + metadata for an item (JSON, no binaries). Caller must be able to see the item. | any auth (item-visible) |

**Upload response / list-item shape:**

```json
{
  "ItemId": "<guid>",
  "ItemType": "Album" | "Artist",
  "ImageType": "Primary",
  "ContentType": "video/mp4",
  "VideoCodec": "h264",
  "ByteLength": 1048576,
  "DurationSeconds": 6.0,
  "Width": 1000,
  "Height": 1000,
  "MoovAtFront": true,
  "BitRateBps": 1398101,
  "Tag": "<sha256-hex>",
  "UploadedAt": "<iso8601>",
  "Warnings": ["moov_not_at_front", "uncommon_video_codec"]
}
```

`AvailableQualities` (list endpoint only) is the set of `?quality=` short sides worth requesting for that
master. `Tag` is the asset's SHA-256; it is also the serve endpoint's `ETag` and changes whenever the
asset changes, so clients revalidate cheaply with `If-None-Match`. `Warnings` is advisory, not fatal:
`moov_not_at_front` means the MP4 lacks faststart and
will start slowly when streamed; `uncommon_video_codec` means the video codec is neither H.264 nor
HEVC; `aspect_not_tall` / `aspect_not_square` mean the asset's shape doesn't match the album slot
it was stored in (see **Album shapes** above). `MoovAtFront` is `null`
for non-MP4 containers. The `GET /artwork/{itemId}` list omits
`ItemType`/`VideoCodec`/`BitRateBps`/`Warnings` and wraps the rest
as `{ "ItemId": <guid>, "Items": [ ... ] }`.

**Faststart remux.** Uploads are never re-encoded — the master is stored at full quality, and
sized renditions are produced at serve time (see **Quality**). The one rewrite is
lossless: an MP4-family upload whose `moov` sits at the back is remuxed (streams copied, alpha
preserved) to move it to the front so playback can start before the file fully downloads. All
metadata in the response (`ContentType`, `ByteLength`, `Tag`, …) describes the stored result, and
`moov_not_at_front` normally only appears when the remux fails.

Status codes (upload): `200`, `400` (bad image type or empty body), `403` (feature disabled or
not admin), `404` (item is not a music album/artist), `415` (unaccepted
`Content-Type`), `422` (not a readable video), `503` (plugin not initialised). Serve/list return
`404` when the feature is disabled, the slot is unknown, or no asset exists; `403` when the item
isn't visible to the caller; serve additionally returns `400` for an unknown `?fallback=` slot.

**Configuration.** Two admin settings govern the feature: `AnimatedArtworkEnabled` (default
`true`) — when `false`, uploads are rejected, serve/list return `404`, and the sync DTOs stop
advertising tags; `AnimatedArtworkTargetResolution` (default `1080`, surfaced as the Quality
dropdown) — the short-side target served renditions and Apple fetches aim for, `0` or negative
meaning original size. Bitrate ceilings follow from the step, not configuration.

**Lifecycle.** When an album or artist is deleted from the library, its animated-artwork assets are
removed automatically, along with every cached rendition of them. Replacing a master drops its
renditions too, so the next request for a size re-cuts it from the new bytes.

### 3.18 `POST /api/norisync/dj/library`

JSON-only. Returns the calling user's **DJ library id** — the GUID that keys the user's
library on the external DJ service — assigning one on the first call. The plugin is the
source of truth: there is exactly **one id per Jellyfin user on this server**, so every
device the user signs in on, and every reinstall, resolves to the same library instead of
uploading a duplicate. Any authenticated user may call it; it only ever reads or creates the
caller's own id.

Request body (optional — an absent or empty body is the same as no proposal):

```json
{
  "ProposedLibraryId": "3f2c9a4e-8b1d-4c6e-9f0a-1b2c3d4e5f60"
}
```

| Field | Type | Meaning |
|-------|------|---------|
| `ProposedLibraryId` | string? | An id the client already holds (e.g. one it minted locally before the server owned it). `null`/blank = no proposal. |

The server resolves the id as follows:

1. The user already has an id → it is returned unchanged and any proposal is ignored
   (`existing`).
2. Otherwise, a proposal that is a non-empty GUID **not already owned by another user** is
   adopted, so the library the client already uploaded under it keeps working (`adopted`).
3. Otherwise a fresh random id is minted (`minted`). A proposal owned by another user is
   never adopted — the caller silently gets a new id instead.

Concurrent first calls for the same user converge on a single id.

Response `200`:

```json
{
  "LibraryId": "3f2c9a4e-8b1d-4c6e-9f0a-1b2c3d4e5f60",
  "Outcome": "adopted"
}
```

| Field | Type | Meaning |
|-------|------|---------|
| `LibraryId` | string | The user's DJ library id, lowercase hyphenated GUID (`D` format). |
| `Outcome` | string | `existing`, `adopted`, or `minted` (see above). |

Status codes:

- `200` — id returned.
- `400` — `ProposedLibraryId` is non-blank but not a non-empty GUID. Body:
  `{ "Error": "ProposedLibraryId must be a non-empty GUID." }`.
- `401` — no or invalid Jellyfin authentication.
- `403` — the request isn't tied to a Jellyfin user (e.g. an API key with no user).
- `503` — plugin not initialised.

Clients should treat `404` as **"plugin too old"** (the route predates this version of the
plugin) and fall back to their previous behaviour.

**The id is a secret.** It is a bearer credential for the DJ service: anyone holding it can
act on that user's library there. It is minted from a random GUID (never derived from the
server id or anything else guessable), is never written to the server log, and is only ever
returned to the user it belongs to. Clients must store it like a token (e.g. Keychain), never
log it, and never put it in URLs that might be logged.

### 3.19 Listening history `/api/norisync/listens`

JSON-only. One listening history per Jellyfin user, shared by all of the user's devices:
each device **uploads the listens it made** and **reads the ones made on the others**. Every
call reads or writes the caller's own history only. The device is the `DeviceId` of the
request's Jellyfin authorization; a request without one is refused, since it could not be
told apart from the devices it should hear from.

A listen:

| Field | Type | Meaning |
|-------|------|---------|
| `Id` | string | The client's id for the listen (a UUID, ≤ 64 chars). Unique per user; the same on every device that holds the listen. |
| `ItemId` | string | The audio item, a GUID in any standard format (served back compact, `N`). |
| `PlayedAt` | int64 | When playback started, Unix **milliseconds**, on the listening device's clock. |
| `ContextType` | string | What it was played from: `album`, `playlist`, `artist`, `station`, … (≤ 32 chars). |
| `ContextId` | string? | The id of that album / playlist / artist when it is a server item; otherwise `null`. |
| `DeviceId` | string | Responses only: the device that made the listen. Ignored on upload. |
| `ListenedSeconds` | number? | How long the listen was heard, in seconds, as the device that made it measured it (pauses and skipped-over audio don't count). Absent or `null`: not measured (an older client) — never `0`. Optional both ways: an older plugin ignores it, an older client never sends it. |
| `Skipped` | bool? | `true`: a **skip** — a play that never counted as a listen. Absent, `null` or `false`: a listen. See *Skips* below. |

**Skips.** Jellyfin counts a play — `PlayCount + 1`, `LastPlayedDate` now — when playback
*starts*, so every skip reaches the user's devices through the sync feed as a play. A client
that rebuilds history from those plays can only tell Nori's skip from a listen in another
client if it knows the skip, so devices share their skips here too. They are kept apart from
listens and served only to a client that asks (`skips=true`): an older client would store one
as a listen. A client sends skips only to a plugin whose feed says `"Skips": true`; an older
plugin ignores the field and would store each as a listen.

#### `POST /api/norisync/listens`

Body `{ "Listens": [ … ] }`, at most **500** per request. Idempotent: a listen whose `Id`
the user already has is left untouched, so a client simply retries a failed upload.

**The heard time grows after the upload.** A client uploads a listen once it counts, while it
is still playing, and uploads it again (same `Id`) whenever its total has grown. The one thing
a repeat upload changes is `ListenedSeconds`, and only when it comes from the device that made
the listen and is **larger** than the stored value (or none is stored): the total only grows,
so the largest is the latest, and a late retry of an early upload never lowers it. A raised
listen moves to the end of the feed (a new sequence number), so every other device reads it
again and keeps the larger value; nothing is added up, so nothing counts twice. A
`ListenedSeconds` that isn't a number from 0 to 86 400 is stored as none — it never refuses the
listen.

**A skip that counts after all** (a long pause before the play threshold) is uploaded again
(same `Id`) without `Skipped`, from the device that made it: it becomes a listen and moves to
the end of the feed, as a raised heard time does. A listen never becomes a skip, and another
device's upload of the id changes neither.

Response `200`: `{ "Epoch": "…", "Accepted": 12 }` — `Accepted` counts the listens that
were new.

- `400` — more than 500 listens, a malformed listen (the whole request is refused), a
  `PlayedAt` more than 24 h ahead of the server clock, or no device id.
- `403` — the request isn't tied to a Jellyfin user. `503` — plugin not initialised.

#### `GET /api/norisync/listens?since=<cursor>&limit=<n>&skips=true&includeOwn=true`

The caller's listens **made on other devices**, in the order the server stored them.
`since` is the `NextSince` of the previous response (`0` the first time); `limit` defaults
to and is capped at **1000**.

- `skips=true` — skips too (`"Skipped": true`). Without it, none: the cursor steps over them.
- `includeOwn=true` — the caller's own listens too. A device keeps its device id through a
  sign-out that wipes its history, so without this it never reads back what it made before.
  A client asks for them on any read from `since=0`, until it reaches the end.

```json
{
  "Epoch": "6f1d…",
  "Listens": [ { "Id": "…", "ItemId": "…", "PlayedAt": 1794000000000, "ContextType": "album", "ContextId": "…", "DeviceId": "…", "ListenedSeconds": 212.4 } ],
  "NextSince": 4812,
  "HasMore": false,
  "HeardTime": true,
  "Skips": true
}
```

- **The cursor is a sequence number, not a time.** A listen made offline is uploaded long
  after it happened and still arrives after the cursor. `NextSince` also steps over the
  caller's own listens, so store it even when `Listens` is empty.
- **`Epoch`** identifies the listen store and changes only if the store is lost or reset.
  A client that sees a different epoch from the one it stored its cursor under must start
  again from `since=0` **and re-upload all of its own listens** — that is how the devices
  put a lost history back.
- **A listen can arrive more than once**, when its device raised its `ListenedSeconds`. A
  client keeps the larger of what it holds and what arrives, and changes nothing else.
- **`HeardTime: true`** says this plugin keeps `ListenedSeconds`. One without the field accepts
  an upload that carries a heard time and stores none, so the client can't tell from the upload.
  A client that sees `HeardTime` on a server for the first time — or again after a response
  without it — uploads its own measured listens again (the repeat upload above raises what the
  server lacks) and reads once more from `since=0` (it may have read these listens before it
  could store a heard time). Absent: an older plugin; heard times sent to it are lost.
- **`Skips: true`** says this plugin keeps skips apart from listens and answers `skips` and
  `includeOwn`. Absent: an older plugin, which ignores both parameters. A client that sees it on
  a server for the first time — or again after a response without it — reads once more from
  `since=0` with `includeOwn=true` (the other devices' skips, and its own listens from before a
  sign-out, lie behind its cursor), and only then sends its skips.
- Listens are kept when their item is deleted; clients skip listens for items they don't
  have. A deleted user's listens are removed by the orphan prune.

Clients should treat `404` on either route as **"plugin too old"**.

### 3.20 Playback sync `/api/norisync/playback`

JSON-only, offered when `/info`'s `Features` holds `"playback"`. A user's devices share what each
is playing, and one can take another's session over. The server holds one **record per device**
(its session, where it is in it, what it is doing) and the **queues** those sessions name. Every
time is the server's clock, Unix milliseconds: no device's clock is stored or compared. Every
change of a record is **pushed** to the user's Nori sockets, so a client reads only to catch up.

- A **session** is a queue's lineage, an id the client mints (1–64 of `A–Z a–z 0–9 - _`) when a
  queue starts. Its **revision** (`QueueRev`) moves on at every edit of the queue. A queue is
  immutable under its `(SessionId, QueueRev)`.
- `403` when the request isn't tied to a Jellyfin user and device, `503` when the plugin isn't
  initialised. A device not heard from in 30 days is forgotten; at most 16 are kept per user (the
  least recently heard from go first). A deleted user's devices go with the orphan prune.

#### `POST /api/norisync/playback/report`

One report, in place of Jellyfin's `Sessions/Playing`, `Sessions/Playing/Progress` and
`Sessions/Playing/Stopped`:

```jsonc
{
  "Seq": 1794000123456,              // > 0, increasing per device
  "Event": "Start",                  // Start | Progress | Stopped | Cursor
  "SessionId": "3f9c…", "QueueRev": 4,
  "Shareable": true,                 // optional, default true; false: never offered (a DJ session)
  "Queue": { … } | null,             // the queue at this revision, a JSON object ≤ 262 144 chars
  "EntryIndex": 12,                  // the current entry
  "ItemId": "4f2a…",                 // the item
  "PositionTicks": 1234000000,       // 10,000 per millisecond
  "Status": "playing",               // playing | paused | stopped: the device after this report
  "PlaySessionId": "…",              // optional, ≤ 128 characters
  "PlayMethod": "DirectPlay",        // optional: DirectPlay | DirectStream | Transcode
  "TakeOver": { "SessionId": "3f9c…" } // optional, with a playing Start only
}
```

1. **Order.** A `Seq` at or below the device's last applied is stale: nothing is applied or passed
   on, answered `200 {"Stale": true}`. (A `Seq` more than a day below is a device that started
   counting again — clock moved back, reinstalled — and is applied.) Send reports one at a time.
2. **The queue.** `Queue`, when present, is stored under `(SessionId, QueueRev)` unless that one is
   stored already. Send it with the first report naming a revision the server hasn't acknowledged.
3. **Take-over.** `TakeOver` moves the named session from whichever other device holds it now
   (so of two devices taking the same session, the later start wins): that device's record loses
   the session, reads paused, and records `MovedTo` (this device). The taker reports a new
   `SessionId` of its own, never the taken one: until this lands the source may store revisions
   of that session, and a queue already stored under a revision is kept. After the reply's record is
   written, it is sent a Jellyfin WebSocket `Playstate` message with `Command: "Pause"` over every
   socket it holds that has talked in the last 60 s, on the server's own timeout — never cancelled
   with the request. No `SupportsMediaControl` is needed, so no client lists Nori as a cast target.
4. **The record** becomes the report: session, revision, entry, item, position (true now), status.
   Its `Version` moves on. It is pushed (below).
5. **Jellyfin** then gets the event on the caller's session — found as Jellyfin's
   `PlaystateController` finds it (`LogSessionActivity` from the request's client, version, device
   and address) — as `PlaybackStartInfo` / `PlaybackProgressInfo` / `PlaybackStopInfo` with the
   fields its own bodies carry (`IsPaused` = status isn't `playing`), so the dashboard, play counts
   and other plugins see what they always saw. A `Stopped` with a `PlaySessionId` also ends that
   play session's transcode. A `Cursor` (a move or queue change with no Jellyfin event: the queue's
   end wrapping to its first track, Next while paused, a queue edit) is never passed on. As with
   Jellyfin, an absent `PlayMethod` is `Transcode`, and `Transcode` with no transcoding job for the
   `PlaySessionId` is passed on as `DirectPlay`.
6. **A device whose session was taken over** and reports it again (the pause never reached it) gets
   no session back: its record keeps its status and position, no session, and while it reports
   `playing` it is answered `MovedTo` (it should pause). Reporting another session clears that.

`204`, or `200 { "Stale": bool, "QueueNeeded": bool, "MovedTo": {"DeviceId", "DeviceName", "SessionId"} | null }`:
`QueueNeeded` — the server holds no queue for the reported session and revision (send it, with a
`Cursor` if no other report is due). `400` for a malformed body (unknown `Event` / `Status` /
`PlayMethod`, a bad or missing `SessionId` or `ItemId`, a negative number, a `Queue` that isn't an
object or is too long, a `TakeOver` without a playing `Start`).

Send reports as they happen; don't replay them later (a late `Start` puts a stale item on the
dashboard and can count a play twice beside the listen history, §3.19). Jellyfin stops a playing
session it hasn't heard from in 5 minutes: while playing, send a `Progress` at least every 4.

#### `GET /api/norisync/playback/devices`

Every device of the user. `Cache-Control: no-store`.

```jsonc
{ "ServerNow": 1794000060000, "Version": 1794000059000,
  "Devices": [ { "DeviceId", "DeviceName", "IsCaller", "SessionId" | null, "QueueRev" | null,
                 "Shareable", "EntryIndex", "ItemId" (32 lowercase hex), "PositionTicks",
                 "PositionAt", "Status", "Live", "UpdatedAt", "Version",
                 "MovedTo": { "DeviceId", "DeviceName", "SessionId" } | null } ] }
```

`PositionAt`: when `PositionTicks` was true (a playing device has played on since by
`ServerNow − PositionAt`). `UpdatedAt`: when the device last reported. `Live`: the device is
playing and can be told to pause now — status `playing`, reported in the last 5 minutes, and it
holds a Jellyfin WebSocket that has talked in the last 60 s (Jellyfin leaves a socket that stopped
sending keep-alives open, so an open one alone proves nothing). A device with no `SessionId` holds
nothing to offer. `Version`: moves on at every change of a record, never below the server's clock;
a client keeps the higher of two copies of a record.

#### `GET /api/norisync/playback/queue?session=<id>&rev=<n>`

The queue as the device sent it (`application/json`), `Cache-Control: private, max-age=31536000,
immutable`. `404` once no device's record names that revision.

#### `DELETE /api/norisync/playback?session=<id>`

The device stopped `<id>`: its session is cleared (status `stopped`) if it still holds it — one it
no longer holds (taken over, replaced) is left alone. Pushed. `204` either way.

#### Pushes

After every change of a record, and whenever a playing device's `Live` flips (its socket opened,
closed or fell silent; checked every 15 s), the record is sent to every Jellyfin WebSocket of the
user whose client is `Nori` and which has talked in the last 60 s — the record's own device
included — as a standard `GeneralCommand`:

```jsonc
{ "MessageType": "GeneralCommand",
  "Data": { "Name": "SendString", "ControllingUserId": "…",
            "Arguments": { "NoriSync": "playback.device",
                           "Payload": "{…one device, as in GET devices…}",
                           "ServerNow": "1794000060000" } } }
```

`IsCaller` in the payload is relative to the receiving socket's device. A device that finds its
own record with `MovedTo` while it plays `MovedTo.SessionId` should pause. Pushes are best-effort: a
client reads `devices` when its socket (re)connects, for what it missed.

---

### 3.21 Song requests `/api/norisync/requests/tracks`

JSON-only. One MusicBrainz **recording** put on SoulSync's wishlist, so a user can ask for a
single song rather than a whole album. SoulSync's URL and **admin** key (`sk_…`; a read key can
only GET) are server-side. Gating as §3.16: **request-gated** = admin when
`LidarrRequireAdmin` is `true` (the one switch for every request).

| Method | Route | Description | Gate |
|--------|-------|-------------|------|
| GET | `` | Caller's song requests, newest first; admins `?all=true` or `?userId=<guid>`. Array of `TrackRequestRecord`. | any auth |
| POST | `/{recordingMbid}` | Requests it. Body (optional fields, from the MusicBrainz result the app shows): `{ "Title", "Artist", "Album", "ReleaseGroupMbid", "AlbumType", "DurationMs" }`; a missing title or artist is read from MusicBrainz. `200` with the caller's `TrackRequestRecord`; `400` unless the id is a MusicBrainz id; `404` when MusicBrainz has no such recording; **`422`** `{ Error, Code: "refused" }` when SoulSync refused it (the profile's request limit, a permission, a blocklist) — `Error` is for the user; **`409`** `{ Error, Code: "not_added" }` when SoulSync wrote nothing (it already has the song, or a manual library match); `503` not configured / unreachable; `504` timed out. | request-gated |
| POST | `/{recordingMbid}/retry` | Asks again with what was stored (after `Failed`). Same answers. `404` if there's no request for it. | request-gated |
| DELETE | `/{recordingMbid}` | Cancels the caller's request (an admin's cancels everyone's). The song leaves SoulSync's wishlist once nobody wants it (best effort). `204`; `404` if the caller has none. | owner or admin |

`POST /api/norisync/soulsync/probe` (**admin**) tries an unsaved URL and key for the config
page: body `{ "BaseUrl", "ApiKey" }`, always `200` with `{ "Status", "Message", "Profiles",
"AlbumsAvailable", "AlbumsMessage" }`. `Status` is `Connected`, `InvalidUrl`,
`MissingApiKey`, `Unreachable`, `TimedOut` (10 s), `Unauthorized`, `ReadOnlyKey` (the key
can't list profiles: `INSUFFICIENT_SCOPE`), `NotSoulSync` or `UnexpectedResponse`.
`AlbumsAvailable` says whether the Lidarr-compatible API answered.

**`TrackRequestRecord` shape:**

```json
{
  "JellyfinUserId": "<guid>",
  "RecordingMbid": "<recording-mbid>",
  "SoulSyncTrackId": "<string>",
  "Title": "<string>",
  "ArtistName": "<string>",
  "AlbumTitle": "<string>" | null,
  "ReleaseGroupMbid": "<release-group-mbid>" | null,
  "SubmittedAt": "<iso8601>",
  "Status": "Queued" | "Searching" | "Downloading" | "Importing" | "Failed",
  "StatusUpdatedAt": "<iso8601>",
  "DownloadProgress": <0..1> | null,
  "LastError": "<string>" | null,
  "RetryCount": <int> | null,
  "LastAttemptAt": "<iso8601>" | null
}
```

A request is removed once the song is in the Jellyfin library, so there is no "available"
state; clients decode `Status` leniently (unknown → `Queued`).

**How it is sent.** `POST /api/v1/wishlist` with `track_data` `{ id: <recording>, name,
artists: [{ name }], album: { name, album_type, images: [] }, duration_ms, source:
"musicbrainz", provider: "musicbrainz" }` and `source_type: "nori"`, then `POST
wishlist/process` (a `409` there means a run is already going). `source`/`provider` make
SoulSync read the id as a MusicBrainz recording; without them it is taken for a Spotify id.
The album has no `id`: a MusicBrainz album id there is a *release*, and with none SoulSync keys
the row by the recording. SoulSync may store the row under another key (a merged catalogue
identity); the key it answers with (`data.track.track_id`) is kept. The wishlist is what tags,
files and imports the download, asks Jellyfin to scan, and retries a miss (every 30 min by
default). **Not** `POST /api/v1/request`: it only transfers a file (never imported), keeps its
records in memory for an hour, and its tasks don't appear in `/downloads`. Wishlist rows are
per SoulSync profile: `SoulSyncProfileId` (`X-Profile-Id`, default 1) on every call, and that
profile's own request limit and permissions apply. Users asking for one song share its row:
status is per recording, and the wishlist row is removed only with the last request.

**Status sync** (the request sync task, every minute; one `GET wishlist` walk and one `GET
downloads` per sweep): in the Jellyfin library (an Audio item whose `MusicBrainzRecording`
provider id is the recording, or one added since the request with the same title and artist,
letters and digits compared) → removed; else SoulSync's download task for it (tasks carry no
wishlist id: matched by title and artist) → `downloading` = `Downloading` with its progress,
`post_processing`/`completed` = `Importing`, `failed`/`not_found` = `Failed` with its error,
anything else `Searching`; else on the wishlist → `Queued`, with its `failure_reason` as
`LastError` once tried; else off the wishlist (SoulSync drops the row when the file is
published, before Jellyfin scans it) → `Importing` for an hour, then `Failed`. A wishlist that
can't be read changes nothing. Between sweeps, Jellyfin's own `ItemAdded`/`ItemUpdated` events
apply the same library rule to each audio item as it is added or its tags are read
(`TrackRequestLibraryWatcher`), so a request clears the moment the song lands rather than on
the next minute.

### 3.22 AAC transcode encoder `/api/norisync/transcode/aac`

`GET` (authenticated, JSON). Which FFmpeg encoder Jellyfin's AAC transcodes use right now, from
Jellyfin's own `EncodingHelper.GetAudioEncoder` (`aac_at` when FFmpeg has AudioToolbox, else
`libfdk_aac` when it has fdk, else the native `aac`):

```json
{ "Encoder": "libfdk_aac", "FfmpegVersion": "7.1.2", "ServerVersion": "12.4.0",
  "Fingerprint": "libfdk_aac|ffmpeg 7.1.2|jellyfin 12.4.0" }
```

The encoder decides the priming, the frames it puts ahead of the audio (2048 measured for
`libfdk_aac`; expected 1024 for `aac`, 2112 for `aac_at`). The client trims exactly that from
every HLS transcode so it plays on the original's timeline. Jellyfin's mux stamps every stream's
first PTS at 10.0 s, so the stream itself doesn't carry the priming. `Fingerprint` changes
whenever the encoder setup can: another encoder, another FFmpeg build (an update, a custom path),
another Jellyfin. A client that measured the priming re-measures when it changes. `FfmpegVersion`
is null when Jellyfin reports none. Older plugins answer 404.

### 3.23 User access `/api/norisync/users`, `/api/norisync/explicit/approved`

Admin only (`RequiresElevation`), JSON, offered when `/info`'s `Features` holds `"userAccess"`.
What an administrator lets each other user do in Nori: play explicit tracks, request albums,
request songs. Nori's Settings › Users and the plugin's own Manage Users page both use these routes. Stored in the plugin's own database (`useraccess.db`), never the plugin
configuration, so saving the settings page can't reset it. An administrator may always do
everything and can't be restricted.

- **Defaults.** A field never set follows the server: requests follow `LidarrRequireAdmin`
  (on = only administrators); explicit tracks are allowed, unless the user's Jellyfin policy
  blocks the `Explicit` tag — then the user is recorded as blocked the first time they're read,
  and stays blocked if that Jellyfin block is later taken off.
- **Explicit tracks are enforced by the client.** The sync applies none of Jellyfin's parental
  rules (blocked or allowed tags, ratings): every track in the user's libraries syncs, flagged,
  and Nori hides or plays it. A change applies on the device at once, with no resync. Jellyfin
  itself still refuses downloads and likes of a track its own policy blocks, so the Users page
  asks the administrator to remove a Jellyfin `Explicit` block (`JellyfinBlocksExplicit`).
- **Requests are enforced here**: every request route answers `403` to a user who may not
  request that kind (album routes: request, releases, grab, search again, artist monitoring;
  song routes: request, retry). Listing and cancelling one's own requests stay open.

#### `GET /api/norisync/users`

```json
{ "Users": [ { "UserId": "…", "Name": "Jane", "IsDisabled": false, "ImageTag": "8dd2f…",
               "AllowExplicit": false, "RequestAlbums": true, "RequestSongs": false,
               "JellyfinBlocksExplicit": true } ],
  "AlbumRequestsAvailable": true, "SongRequestsAvailable": false }
```

Every non-administrator, by name, with what they may do after the defaults. `ImageTag` (null
without a picture) changes when the user's picture does: the picture is Jellyfin's
`GET /UserImage?userId={UserId}&tag={ImageTag}` (authenticated).

#### `POST /api/norisync/users/{userId}`

Body `{ "AllowExplicit"?: bool, "RequestAlbums"?: bool, "RequestSongs"?: bool }`: the fields to
change; a missing one stays. Returns the user as in the list; `400` for an administrator, `404`
for no such user.

#### `GET /api/norisync/explicit/approved`

`{ "TrackIds": ["…"] }`, most recently approved first. One list for every user without explicit
access.

#### `PUT` / `DELETE /api/norisync/explicit/approved/{trackId}`

Approves a track (`404` when the id isn't a track) or takes the approval back (always `204`).

#### Pushes

After a change, the affected users' Nori sockets that talked in the last 60 s (a user's own
change; every user recorded without explicit access for an approval) get a `GeneralCommand` /
`SendString` with `Arguments: { "NoriSync": "user.access" }` and nothing else. The device then
reads §3.10 and §3.7 again. A device that isn't connected reads them on its next sync.

### 3.24 Library adds `/api/norisync/library/adds`

JSON-only, offered when `/info`'s `Features` holds `"libraryAdds"`. In Nori a library can be
set to show only what the user adds: its albums and songs sync like any other's but stay out
of the user's library until added (or liked, downloaded, put in a playlist). These routes share
what a user added, and took out again, among their devices. Every call reads or writes the
caller's own adds; the device is the request's `DeviceId`, and a request without one is refused.

A change:

| Field | Type | Meaning |
|-------|------|---------|
| `ItemId` | string | The album or audio item, a GUID in any standard format (served back compact, `N`). |
| `Kind` | string | `album` or `track`. |
| `Added` | bool | Whether the item is in the library after the change; `false` is a removal. |
| `At` | int64 | When the change was made, Unix **milliseconds** on the client's clock. |
| `DeviceId` | string | Responses only: the device that made the change. Ignored on upload. |

**The newest change of an item wins**, by `At`; a tie keeps the stored change. A client stamps a
change past any change of the item it has seen (at least 1 ms later), so a change made after
reading another device's wins over it whatever the two clocks say. Only the latest change of each
item is kept, removals included (a removal must reach the devices that still show the item).

#### `POST /api/norisync/library/adds`

Body `{ "Changes": [ … ] }`, at most **500** per request. A change older than (or as old as)
the stored one is ignored, so a client simply retries a failed upload. Response `200`:
`{ "Epoch": "…", "Applied": 3, "Refused": 0 }`: the changes stored, and the malformed ones
skipped (no GUID `ItemId`, an unknown `Kind`, an `At` ≤ 0). One bad change never refuses the
batch. An `At` more than 24 h ahead of the server clock (a device clock set ahead) is stored at
the server's time.

- `400`: more than 500 changes, or no device id. (Plugins before `Refused` answered `400` to a
  whole batch holding one malformed or far-future change; a client sets such a change aside.)
- `403`: the request isn't tied to a Jellyfin user. `503`: plugin not initialised.

When a change is stored, the user's Nori sockets that talked in the last 60 s get a
`GeneralCommand` / `SendString` with `Arguments: { "NoriSync": "library.adds" }` and nothing
else: the device reads the feed.

#### `GET /api/norisync/library/adds?since=<cursor>&limit=<n>&includeOwn=<bool>`

The changes stored by the caller's **other** devices, in the order the server stored them.
`limit` defaults to and is capped at **1000**.

`includeOwn=true` returns the caller's own changes too. A device that signed out holds none of
its changes but keeps its `DeviceId`, so it sends this on every page while it reads the feed from
`since=0` again, until a page comes back with `HasMore: false`. An older plugin ignores the
parameter.

```json
{
  "Epoch": "6f1d…",
  "Changes": [ { "ItemId": "…", "Kind": "album", "Added": true, "At": 1794000000000, "DeviceId": "…" } ],
  "NextSince": 912,
  "HasMore": false
}
```

The cursor and `Epoch` work as §3.19's: `NextSince` is a sequence number that steps over the
caller's own changes too (store it even when `Changes` is empty), a stored change takes a new
sequence (so a device past its old one reads it again), and a client that sees a new `Epoch`
reads from `since=0` and uploads all of its changes again. Changes are kept when their item is
deleted; a deleted user's are removed by the orphan prune.

Clients treat `404` on either route as **"plugin too old"**, and keep the adds in iCloud instead.

## 4. MessagePack DTO definitions

Tables below list each field with its `[Key(N)]` index.

### 4.1 `SyncAlbumsResponse`

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | int | `TotalCount` | Total albums pre-pagination. |
| 1 | int | `StartIndex` | Echo of query `startIndex`. |
| 2 | `SyncAlbumDto[]` | `Albums` | See §4.2. |
| 3 | `SyncArtistDto[]` | `Artists` | See §4.4. All artists referenced by albums/tracks on this page. |
| 4 | `Guid[]?` | `DeletedAlbumIds` | Tombstones. Present on `/changes`, empty on `/albums`. |
| 5 | `Guid[]?` | `DeletedTrackIds` | Tombstones. |
| 6 | `Guid[]?` | `DeletedArtistIds` | Tombstones. Present on `/changes`, empty on `/albums`. |

### 4.2 `SyncAlbumDto`

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | Guid | `Id` | |
| 1 | string | `Name` | Default `""`. |
| 2 | int? | `ReleaseYear` | |
| 3 | string? | `Description` | |
| 4 | `Guid[]?` | `AlbumArtistIds` | Cross-reference into `Artists`. |
| 5 | `string[]?` | `Genres` | |
| 6 | `SyncTrackDto[]?` | `Tracks` | See §4.3. Full set when `TracksArePartial=false`; delta when `true`. |
| 7 | string | `SortName` | Default `""`. |
| 8 | DateTime | `DateAdded` | When the album first appeared in the library. |
| 9 | bool | `TracksArePartial` | `true` on `/changes` when only some tracks of the album changed. Merge, don't replace. Always `false` on `/albums`. |
| 10 | string? | `MusicBrainzReleaseGroupId` | MusicBrainz release-group id, sourced from Jellyfin's `ProviderIds["MusicBrainzReleaseGroup"]`. `null` when the album has no MusicBrainz metadata. This is the canonical "album" identifier used by Lidarr (`foreignAlbumId`) and by the plugin's `/api/norisync/lidarr/albums/{mbid}/tracks` and `/api/norisync/lidarr/covers/release-group/{rgid}` endpoints. |
| 11 | float? | `NormalizationGain` | Album gain in dB relative to −18 LUFS (§3.1 › Loudness): `-18 − LUFS` of the album's tracks measured end to end. Jellyfin measures only albums of more than one track. Always written: `nil` means the server has none; an absent key means a plugin without the field. |

### 4.3 `SyncTrackDto`

Audio-feature fields (`Bpm`, `KeyRoot`, `KeyMode`) are **not part of this
DTO**. The per-track waveform and true peak are served separately from
`GET /api/norisync/waveform/changes` (§4.9).

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | Guid | `Id` | |
| 1 | string | `Name` | Default `""`. |
| 2 | `Guid[]?` | `ArtistIds` | Cross-reference into `Artists`. |
| 3 | bool | `Liked` | Favorite flag for the calling user. |
| 4 | long | `RuntimeTicks` | Duration in 100-ns ticks. |
| 5 | string | `Container` | `"flac"`, `"mp3"`, … Default `""`. |
| 6 | int? | `SampleRate` | Hz. |
| 7 | string | `SortName` | Default `""`. |
| 8 | int? | `IndexNumber` | Track number on disc. |
| 9 | int? | `ParentIndexNumber` | Disc number. |
| 10 | int | `PlayCount` | Calling user's play count. Updates flow through `/changes` as `Track Modified` records on `PlaybackFinished` / `TogglePlayed`; `PlaybackProgress` events are filtered out. |
| 11 | DateTime? | `LastPlayedDate` | Calling user's last played timestamp (UTC). Updates with the same cadence as `PlayCount`. |
| 12 | string? | `CoverTag` | Cache tag for the track's own Primary image, populated only when distinct from the album's Primary (server-side dedup by path, BlurHash, dimensions+mtime). Use with `/Items/{Id}/Images/Primary?tag={CoverTag}`. `null` → fall back to the album's Primary image. |
| 13 | long? | `FileSize` | Media file size in bytes, from Jellyfin's library scan. `null` when Jellyfin has no size on record. |
| 14 | string? | `MusicBrainzRecordingId` | MusicBrainz recording MBID from `ProviderIds["MusicBrainzRecording"]` (Picard's "MusicBrainz Track Id"). Recording-level, shared across releases — not the release-track id. `null` when the file isn't MusicBrainz-tagged. |
| 15 | bool | `Explicit` | `true` when the track has a Jellyfin tag equal to `Explicit` (case-insensitive, surrounding whitespace ignored). The tag list itself is not sent. Tag edits save the item, so they flow through `/changes` as `Track Modified`. Tracks synced before this field existed decode it as `false` until re-fetched — clients should run one full sync after upgrading. |
| 16 | float? | `NormalizationGain` | Track gain in dB relative to −18 LUFS (§3.1 › Loudness): measured (`-18 − LUFS`), else a `REPLAYGAIN_TRACK_GAIN` tag. Always written: `nil` means the server has none; an absent key means a plugin without the field. |

### 4.4 `SyncArtistDto`

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | Guid | `Id` | |
| 1 | string | `Name` | Default `""`. |
| 2 | string? | `Description` | |
| 3 | string | `SortName` | Default `""`. |
| 4 | string? | `MusicBrainzId` | MusicBrainz artist id, sourced from Jellyfin's `ProviderIds["MusicBrainzArtist"]`. `null` when the artist has no MusicBrainz metadata. Lets clients pivot directly into `/api/norisync/lidarr/artists/{mbid}/albums` and the cover proxy without a fuzzy-name match. |

### 4.5 `SyncPlaylistsResponse`

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | int | `TotalCount` | |
| 1 | int | `StartIndex` | |
| 2 | `SyncPlaylistDto[]` | `Playlists` | See §4.6. |

### 4.5a `PlaylistChangesResponse`

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | int | `TotalCount` | Count of changed playlists visible to the caller, before pagination. |
| 1 | int | `StartIndex` | |
| 2 | `SyncPlaylistDto[]` | `Playlists` | Added/modified playlists visible to the caller, in full. See §4.6. |
| 3 | `Guid[]` | `DeletedPlaylistIds` | Playlists to drop locally: deleted, or no longer visible to the caller. Not paginated. |

### 4.6 `SyncPlaylistDto`

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | Guid | `Id` | |
| 1 | string | `Name` | Default `""`. |
| 2 | string? | `Description` | |
| 3 | `PlaylistTrackEntry[]?` | `Tracks` | See §4.7. |
| 4 | Guid | `OwnerUserId` | User id of the playlist owner. `Guid.Empty` if unowned. |
| 5 | string | `OwnerUsername` | Owner's username. Default `""` if unknown/unowned. |
| 6 | bool | `IsOwner` | `true` when the playlist is owned by the calling user. |

### 4.7 `PlaylistTrackEntry`

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | Guid | `TrackId` | |
| 1 | int | `SortOrder` | Zero-based position. |

### 4.8 `WaveformChangesResponse`

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | long | `TotalCount` | Records matching the query pre-pagination. |
| 1 | int | `StartIndex` | |
| 2 | `WaveformChangeDto[]?` | `Items` | See §4.9. |
| 3 | DateTimeOffset? | `LatestProcessedAt` | Use as the next `since` cursor. |

### 4.9 `WaveformChangeDto`

> **Breaking change.** Embeddings were removed from the plugin. The
> `ModelVersion` and `Embedding` fields are gone and the remaining keys were
> renumbered (`ProcessedAt` → `[Key(1)]`, `SourceMtime` → `[Key(2)]`,
> `Waveform` → `[Key(3)]`, `WaveformVersion` → `[Key(4)]`). Clients pinned to
> the old `EmbeddingChangeDto` key indices must update. Loudness gains are on
> the track and album DTOs (§4.2, §4.3).

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | Guid | `ItemId` | Jellyfin audio item id. |
| 1 | DateTimeOffset | `ProcessedAt` | UTC. |
| 2 | long | `SourceMtime` | Source file mtime, ticks. |
| 3 | byte[]? | `Waveform` | Packed low-res waveform. See §4.10. `null` when analysis failed for the track. |
| 4 | string? | `WaveformVersion` | Analyzer version (e.g. `"waveform-v5.7"`). Bumped on any format or algorithm change; clients should re-fetch when it differs from their cached copy. |
| 5 | byte[]? | `MixProfile` | 48-byte beat mix descriptor. See §4.11. `null` when the track is too short (< 8 s) or silent for one, or the row hasn't been analysed since the descriptor was added. |
| 6 | string? | `MixProfileVersion` | Descriptor version, `"mixprofile-v1"`. Set whenever the track was analysed, even when `MixProfile` is `null`. Treat any other value as no descriptor. |
| 7 | bool | `WaveformUnchanged` | `true` only for a client that sent `omitUnchangedWaveforms` (§3.4): `Waveform` was left out because the client already holds it — keep the stored one. |
| 8 | float? | `TruePeak` | The source's true peak in dBTP: every channel at the source rate, 4× oversampled (ffmpeg `ebur128=peak=true`, in the same decode as the waveform), 0.1 dB steps. `null` for silence or a row not measured yet (`TruePeakVersion` tells which). Tells a client how far the track can be turned up before it clips. |
| 9 | string? | `TruePeakVersion` | The peak's measurement, `"truepeak-v1"`, set whenever the row's peak was measured: with it, a `null` `TruePeak` is silence; without it, the row isn't measured yet — or its decode reported no peak, which is never sent as silence. A change to it alone re-sends the row. |

Keys 5–9 are additive: a client that predates them ignores them, and a row
from a server that predates them reads them as `null` / `false`.

A row is stale until its peak was measured (`truepeak-v1`), so the first
analysis run after upgrading decodes every track once more; the waveform and
descriptor come out the same, and the row resurfaces on the feed with a bumped
`ProcessedAt` for its peak alone — with `omitUnchangedWaveforms`, without its
waveform.

### 4.10 `Waveform` binary layout

The `Waveform` byte blob carried on `WaveformChangeDto.Waveform` is a compact
per-track visualizer stream. Current version: **`waveform-v5.7`** (v6 wire format,
30 frames/second). The wire layout is unchanged from v5.6 — only the analysis mapping
changed (per-band normalization, soft-knee contrast, attack/release smoothing) to make the
bars read as livelier and more distinct; no client decoder change is required.

**Structure.** 4-byte magic header followed by N frames of 4 bytes each.

```
[0x4C, 0x54, 0x06, 0x00]  ← magic: "LT" + format version 6 + reserved
[b3, b2, b1, b0]          ← frame 0 (big-endian 32-bit word)
[b3, b2, b1, b0]          ← frame 1
...
```

Clients **must** reject any blob that doesn't start with the exact 4-byte
magic — older formats (including the 60 Hz v5 stream) carried a different
version byte and have no trailer to distinguish them.

**Frame rate.** Frames are emitted at 30 Hz (one frame every ~33.3 ms). Total
frame count ≈ `track_seconds × 30`; it varies by ±1 depending on track length.

**Per-frame packing.** Each 32-bit word packs a global kick onset flag, five
per-band onset flags, and 5 band magnitudes:

| Bits  | Field    | Range  | Meaning |
|-------|----------|--------|---------|
| 31    | kick     | 0 or 1 | Global HPSS kick-drum onset detected this frame. |
| 30    | onset_b0 | 0 or 1 | Per-band transient flag for band 0. |
| 29    | onset_b1 | 0 or 1 | Per-band transient flag for band 1. |
| 28    | onset_b2 | 0 or 1 | Per-band transient flag for band 2. |
| 27    | onset_b3 | 0 or 1 | Per-band transient flag for band 3. |
| 26    | onset_b4 | 0 or 1 | Per-band transient flag for band 4. |
| 25–22 | b0       | 0–15   | Low bass (60–110 Hz). |
| 21–18 | b1       | 0–15   | Upper bass / warmth (110–250 Hz). |
| 17–14 | b2       | 0–15   | Mids — vocals, snare body, guitars (250–900 Hz). |
| 13–10 | b3       | 0–15   | Highs — snare snap, presence (900–2000 Hz). |
| 9–6   | b4       | 0–15   | Air — cymbals, openness (2000–6000 Hz). |
| 5–0   | reserved | 0      | Reserved; currently always zero. |

Bar magnitudes are 4-bit linear: divide by 15 to recover a 0–1 float. The
global `kick` bit is the dedicated HPSS sub-bass onset flag (independent of
band 0); the five `onset_bX` bits are cheaper per-band spectral-flux flags
intended for visual sparkle (per-bar pulse, glow, particle triggers).

**Decoding example (pseudocode):**

```
assert(bytes[0..4] == [0x4C, 0x54, 0x06, 0x00])
for i in 0 ..< (bytes.count - 4) / 4:
    off = 4 + i * 4
    word = (bytes[off] << 24) | (bytes[off+1] << 16) | (bytes[off+2] << 8) | bytes[off+3]
    kick     = (word >> 31) & 0x1
    onset_b0 = (word >> 30) & 0x1
    onset_b1 = (word >> 29) & 0x1
    onset_b2 = (word >> 28) & 0x1
    onset_b3 = (word >> 27) & 0x1
    onset_b4 = (word >> 26) & 0x1
    b0       = (word >> 22) & 0xF   // divide by 15.0 for 0..1
    b1       = (word >> 18) & 0xF
    b2       = (word >> 14) & 0xF
    b3       = (word >> 10) & 0xF
    b4       = (word >>  6) & 0xF
```

### 4.11 `MixProfile` binary layout (`mixprofile-v1`)

A fixed 48-byte, **little-endian** beat descriptor per track, for beat-synced
crossfades. It is computed from the same decode as the waveform (ffmpeg, mono
44.1 kHz), so it shares the waveform's timeline: every time is a `u32` in
**0.1 ms units (100 µs) from the first decoded sample** of the original file.
For a Jellyfin original streamed as the `Static=true` file that is playback's
timeline; a transcode's encoder priming can shift it (up to ~50 ms).

It describes two regions, each a steady beat lattice fitted by least squares to
the tracked beats in it:

- **HEAD** — the first 60 s, `[0, min(60 s, duration)]`.
- **TAIL** — the last 90 s, `[max(0, duration − 90 s), duration]`. On a track
  under 150 s the regions overlap; under 60 s they are the same span.

```
offset  size  field
0       1     'M' (0x4D)
1       1     'P' (0x50)
2       1     format = 0x01
3       1     flags: bit0 HEAD valid, bit1 TAIL valid,
                     bit2 HEAD downbeat confident, bit3 TAIL downbeat confident,
                     bits 4–7 zero
4       20    HEAD region block
24      20    TAIL region block
44      4     u32 outroRecedesAt (0.1 ms); 0xFFFFFFFF = none
```

Region block (20 bytes):

| Offset | Type | Field | Meaning |
|--------|------|-------|---------|
| +0 | u32 | `periodMicros` | Beat period in **µs**, folded into 80–160 BPM (375 000–750 000). |
| +4 | u32 | `referenceBeat` | A lattice beat near the middle of the region's supported beats (0.1 ms). Beat *k* of the lattice is `referenceBeat + k · period`. |
| +8 | u32 | `firstBeat` | First confident beat of the region (0.1 ms), on the lattice. |
| +12 | u32 | `lastBeat` | Last confident beat of the region (0.1 ms), on the lattice. |
| +16 | u8 | `confidence` | 0–255: how well the lattice holds (below). |
| +17 | u8 | `downbeatOffset` | Bar phase, 0–3: beats `referenceBeat + (downbeatOffset + 4m) · period` start bars. 255 = unknown. |
| +18 | u8 | `downbeatConfidence` | 0–255. |
| +19 | u8 | reserved | 0. |

**An invalid region is 20 zero bytes with its valid flag clear.** The blob is
`null` only for a track under 8 s or silent (below −80 dBFS); an audible track
with no clear beat still gets a blob, flags `0x00`, so it isn't re-analysed
every run.

**Field semantics.**

- **Lattice.** `firstBeat ≤ referenceBeat ≤ lastBeat`, and both ends are lattice
  beats: `(firstBeat − referenceBeat) / period` is an integer to within the
  0.1 ms rounding. Extrapolate beyond `[firstBeat, lastBeat]` only with care —
  the region's music may not have a beat there (a beatless intro or outro).
- **Tempo folding.** The tracker's tempo is folded into 80–160 BPM. A track
  tracked at 60 BPM reports 120 (every other lattice beat falls between the
  kicks); one tracked at 180 reports 90 (every other kick, the parity with more
  low-band weight).
- **Supported beat.** A tracked beat that is a real onset (its broadband or
  40–150 Hz level over the 93 ms after it is ≥ 0.65 dB above the 93 ms before)
  and lies within **±15 ms** of the lattice. `firstBeat` / `lastBeat` are the
  first / last supported lattice beats that start / end a run of at least 3
  supported beats in 4, so a stray onset in an intro doesn't count.
- **`confidence`** = (supported tracked beats ÷ all tracked beats inside
  `[firstBeat − ½·period, lastBeat + ½·period]`) × min(1, supported ÷ 16), × 255.
  A region is valid only with ≥ 8 supported beats and confidence ≥ 0.25 (64).
  A drifting tempo (live playing) reads low; a programmed beat reads near 255.
- **Downbeat** (best effort). Low-band (≈40–150 Hz) energy at each of the 4 beat
  positions, normalised within every whole bar between `firstBeat` and
  `lastBeat`, then averaged. `downbeatOffset` is the strongest position;
  `downbeatConfidence` is `(best − runner-up) / best` × 255 (an even
  four-on-the-floor reads ~0). Unknown (255, confidence 0) with fewer than 4
  whole bars or no contrast at all. The flag bit is set at confidence ≥ 0.2
  (51) — **use the offset only when the flag is set.**
- **`outroRecedesAt`** (track-wide; computed for the tail). The time after which
  the 1.5 s-smoothed 40–150 Hz RMS stays below **0.5 ×** its 75th percentile over
  the whole track, all the way to the end — sharpened to the end of the last
  ~46 ms block above that line. `0xFFFFFFFF` when the track has no low end, or
  the line is crossed within the last second (it ends at full energy). It may
  lie before the tail region on a long outro.

Clients **must** reject any blob that isn't exactly 48 bytes starting
`4D 50 01`, and should treat a `MixProfileVersion` other than
`"mixprofile-v1"` as no descriptor.

**Decoding example (pseudocode):**

```
assert(len(b) == 48 and b[0..3] == [0x4D, 0x50, 0x01])
u32(o) = b[o] | b[o+1] << 8 | b[o+2] << 16 | b[o+3] << 24
region(o, valid, downbeatFlag):
    if not valid: return none
    period = u32(o) / 1e6                       // seconds
    ref    = u32(o + 4) / 1e4                   // seconds
    first  = u32(o + 8) / 1e4
    last   = u32(o + 12) / 1e4
    conf   = b[o + 16] / 255
    bar    = b[o + 17] if downbeatFlag and b[o + 17] <= 3 else unknown
head  = region(4,  b[3] & 1, b[3] & 4)
tail  = region(24, b[3] & 2, b[3] & 8)
outro = none if u32(44) == 0xFFFFFFFF else u32(44) / 1e4
beat_time(region, k) = region.ref + k * region.period
```

**Golden blob** (fixed field values, pinned by `MixProfileAnalyzerTests.GoldenBlob_ForFixedFields`):
head 483 871 µs (124 BPM), reference 30.1234 s, first 0.6073 s, last 59.6395 s (±61 beats),
confidence 242, downbeat 3 (confidence 180, confident); tail 468 750 µs
(128 BPM), reference 205.3125 s, first 150.0 s (−118 beats), last 239.0625 s (+72), confidence 200,
downbeat unknown; outro recedes at 240.1 s.

```
4D500107 1F620700B2980400B9170000AB190900F203B400 0E27070005541F0060E31600617A2400C8FF0000 E8A22400
```

### 4.12 `AudioInfoDto`

Returned by `GET /api/norisync/audio/{id}/info` (§3.15). All sample counts are per channel.

| Key | Type | Field | Notes |
|-----|------|-------|-------|
| 0 | string | `Codec` | ffprobe codec name (`"flac"`, `"mp3"`, `"aac"`, `"alac"`, …). Default `""`. |
| 1 | int | `SampleRate` | Hz. |
| 2 | int | `Channels` | Channel count. |
| 3 | long | `TotalFrames` | Exact playable sample frames (after encoder delay/padding is trimmed). Use with `SampleRate` for exact EOF. |
| 4 | bool | `TotalFramesExact` | `true` when `TotalFrames` came from container metadata / a lossless stream's exact count; `false` when approximated from duration. Only treat `TotalFrames` as a hard EOF boundary when `true`. |
| 5 | int? | `EncoderDelay` | Priming samples the encoder prepended. `null` for lossless / unknown. |
| 6 | int? | `EncoderPadding` | Padding samples appended to fill the final frame. `null` for lossless / unknown. |
| 7 | bool? | `MoovAtFront` | MP4 `moov` precedes `mdat` ("faststart"). Only set for MP4/M4A/MOV; `null` otherwise. |
| 8 | long | `DurationTicks` | Jellyfin's recorded duration (100-ns ticks), echoed for cross-checking against `TotalFrames`. |

**Exactness by container.** MP4/M4A (AAC, ALAC) → `iTunSMPB` tag (delay, padding, frame count).
MP3 → Xing/Info + LAME header (frame count × samples-per-frame − delay − padding). Lossless
(`flac`, `alac`, `pcm_*`, …) → the stream's own sample count, with delay/padding `0`. Anything
else is fully decoded and counted (`ffprobe -count_samples`), still exact but with delay/padding
left `null`. Only a file that even a full decode can't read falls back to
`round(duration × sampleRate)` with `TotalFramesExact = false`.

---

## 5. Versioning

- New fields get new, higher `[Key]` numbers; within a stable major version,
  existing numbers are never repurposed and removed fields leave a gap.
- Clients should ignore unknown key indexes and tolerate short arrays.
- Breaking changes to existing fields bump the plugin's minor version
  (reported by `GET /api/norisync/info`).
- **Embedding removal.** Embeddings and the external embedder companion were
  removed. The `/api/norisync/embedding/*` routes are now `/api/norisync/waveform/*`,
  `EmbeddingChangeDto` became `WaveformChangeDto` with the `ModelVersion` and
  `Embedding` fields dropped and remaining keys renumbered (§4.9), and the
  waveform stream dropped from 60 Hz to 30 Hz (magic version byte `0x05` →
  `0x06`, §4.10). Clients must update to the new routes, key layout, and frame
  timing. This is a one-time break announced via a minor-version bump.
  Existing 60 Hz waveforms are converted to 30 Hz server-side on upgrade (an
  exact in-place downsample, no re-analysis) and resurface on the waveform feed
  with a bumped `ProcessedAt`, so clients pick them up on the next sync without
  waiting for the nightly analysis task.
- **Mix descriptor (`mixprofile-v1`).** `WaveformChangeDto` gained `MixProfile`
  (Key 5) and `MixProfileVersion` (Key 6), additively (§4.9). A track is
  up to date only when both its `WaveformVersion` and `MixProfileVersion` match
  the server's, so the first analysis run after upgrading re-decodes every
  track once (about one waveform pass) and each row resurfaces on the waveform
  feed with a bumped `ProcessedAt` — clients get the descriptor through their
  existing cursor. A change to the descriptor's layout or to what a field means
  bumps the version string (and, for the layout, the format byte at offset 2);
  clients treat an unknown version as no descriptor, never a guess. The
  per-beat grid of earlier builds is gone and is not coming back on this feed.
