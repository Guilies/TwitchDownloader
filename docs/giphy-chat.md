# GIPHY chat rendering

Native Twitch GIPHY messages are downloaded and animated in standalone chat
renders and both combined video/chat paths. No extra render setting or GIPHY API
key is required. Enable image embedding when saving chat JSON for offline use.
For an older JSON download, Chat Update's **Embed missing** action also retrieves
GIF metadata for messages that still exist on Twitch.

## Acquiring native GIF messages

Twitch's public web client carries live GIF fragments as `gif: { id, url }` and
normalizes them to `content: { __typename: "GifContent", gifID, url }`, retaining
the fragment text as an accessible label. See the
[live fragment adapter](https://assets.twitch.tv/assets/53884-6f3a64e86846950059b9.js).

The client's `VideoCommentsByOffsetOrCursor` query still selects only `text` and
`emote { id emoteID from }` on VOD message fragments. See the
[VOD chat query bundle](https://assets.twitch.tv/assets/90643-828ab328a0fd1acf9296.js).
Read-only requests against `https://gql.twitch.tv/gql` rejected `content`, `gif`
and `gifContent` on `VideoCommentMessageFragment`; `gif` was also rejected on
`VideoCommentMessage`.

The separate `message(id: ...)` query retains `GifContent` for archived chat IDs.
After downloading replay comments, `TwitchGifMetadata` enriches them through
this query, using batches of 50 aliases with at most two requests in flight.
GIF and emote IDs use distinct aliases because their GraphQL types differ:

```graphql
query ChatGifMetadata {
  m0: message(id: "2df06102-5b90-43ae-8934-8de31d3386ae") {
    id
    content {
      fragments {
        text
        content {
          __typename
          ... on GifContent { gifID: id url }
          ... on Emote { emoteID: id }
        }
      }
    }
  }
}
```

This was verified with a real GIF in
[VOD 2882809082 at 6:00:02](https://www.twitch.tv/videos/2882809082?t=6h0m2s):
`[marching band happy dance GIF by UCF Marching Knights]`, GIPHY ID
`ef4syBUGUtRUzzOTtk`. The normal combined renderer downloaded and rendered the
message successfully on October 9, 2026.

All unique replay message IDs are checked, without guessing from labels or
subscriber badges. Existing GIF metadata is reused, and messages without GIFs
are left unchanged. Plain text downloads keep their labels without these extra
requests. Metadata lookups add network work to JSON/HTML downloads; transient
rate limits and server errors have bounded retries. Missing messages, unavailable
metadata, or removed images retain their text labels. Native chat acquisition
still depends on Twitch's unofficial GraphQL API and its message retention.

## Archive format

Chat JSON version 1.5.0 adds optional `gif` metadata to a message fragment:

```json
{
  "text": "The original GIF description",
  "gif": {
    "id": "the-giphy-id",
    "url": "https://media.giphy.com/media/the-giphy-id/giphy.gif"
  }
}
```

Existing fragments and older chat files remain supported. Downloads and chat
updates write native GIF metadata in this shape. A source/importer with a live
payload can also preserve its `gif` object here.

`embeddedData.gifs` holds original GIF/WebP bytes using the existing
`EmbedEmoteData` structure. Its `id` is the uppercase SHA-256 hex digest of the
normalized media URL (path plus query, excluding fragment), and `imageScale` is
1. Cache files use that digest under the `gifs` cache directory. Download/update
embedding includes these images. Rendering supports embedded data, disk cache,
and online fetching without requiring third-party emote options. Offline mode
does not fetch missing GIFs.

Only HTTPS GIPHY media image URLs are accepted. Missing or undecodable images
fall back to the message label. An unlabeled unavailable image displays
`[GIF unavailable]`. GIFs reserve rows below preceding text and scale to the
chat width and height; the default upper bounds are 240 by 160 pixels at the
reference font size, without upscaling. Animations use the existing VOD-clock
emote compositor, including its mask path. Animated GIFs prevent the combined
pipeline from reducing chat frame rate as though all images were static.
HTML export supports embedded GIFs and remote image URLs as well.

## Validation

Rendering tests use an authored two-frame GIF, with unequal 200 ms and 400 ms
frame durations. Metadata tests reproduce the real replay label and lookup
payload above, with tracking parameters removed from the GIPHY URL.
Coverage includes archive round-trip/cloning, optional metadata conversion,
offline cache and corrupt-embed fallback, cancellation, deduplication, narrow
layouts, extreme aspect ratios, following text, and HTML export. Lookup tests
also verify batching, duplicate IDs, ordinary messages, mismatched IDs, partial
GraphQL responses, rate limiting, failure fallback, and cancellation.

The FFmpeg integration tests render and encode both combined paths, then decode
pixels from the resulting MP4s to verify GIF animation after a fractional chat
trim. They also verify output dimensions, frame rate, duration, audio, and the
video pane. FFmpeg/ffprobe must be on PATH (or set `FFMPEG_PATH`); the existing
integration harness returns early when these tools are unavailable.

```powershell
dotnet test TwitchDownloaderCore.Tests/TwitchDownloaderCore.Tests.csproj --filter "FullyQualifiedName~GifMessageTests|FullyQualifiedName~TwitchGifMetadataTests|FullyQualifiedName~GifAnimationSurvivesBothCombinedEncodingPaths"
```

The real four-second combined sample was also inspected after encoding: it
contains the animated native GIF, the downloaded VOD, and audio, at 640x360 and
30 fps. Local validation artifacts are under `artifacts/giphy-validation/`
(ignored by Git). The source VOD and message may eventually expire; routine
regression tests use local fixtures and do not require Twitch access.
