# How it works

## Plex endpoints

All checked against the live service before the plugin was written.

| What | Request |
| --- | --- |
| Anonymous token | `POST https://clients.plex.tv/api/v2/users/anonymous` with `X-Plex-Product`, `X-Plex-Version`, `X-Plex-Client-Identifier`, `X-Plex-Platform`; the answer's `authToken` is the token. |
| Genres | `GET https://epg.provider.plex.tv/` (the `GridChannelFilter` list maps genre keys to names). |
| Channel list | `GET https://epg.provider.plex.tv/lineups/plex/channels`. The lineup depends on the caller's IP address; its title says which country (“Plex Channels in GB”). Sending `X-Forwarded-For: <an IP in another country>` gets that country's lineup. Each channel has a `gridKey`, a `slug`, a logo, genre keys and a stream path in `Media[0].Part[0].key`. |
| Guide | `GET https://epg.provider.plex.tv/grid?channelGridKey=<gridKey>&date=YYYY-MM-DD` - one channel, one UTC day (runs a little either side of midnight). 404 means Plex has no guide for that channel. |
| Stream | `GET https://epg.provider.plex.tv/library/parts/<id>.m3u8?X-Plex-Token=…` returns an HLS master playlist (needs the token). A channel outside the caller's country gets 404 “Channel not available in current location”, so for another region's channel the plugin sends that region's address with the master and variant playlist requests. Its variant playlists stay on the provider, the segments come from the channel's own CDN. |

The provider answers about 500 requests a minute from one address (`x-ratelimit-limit`) and 429 beyond that, so
every bulk request (guide days, stream checks) goes through one pacer (120 a minute by default: in practice Plex starts refusing at about 200).
Playback counts towards the same limit, so checks drop to 60 a minute while a stream runs, and a 429 on anything,
streams included, stops the bulk requests for a minute.

## Channel refresh (startup, daily 3am)

1. Get or reuse the token, fetch genres and the channel list; DRM channels are left out.
2. Check each ticked channel's stream: master playlist, media playlist, then the first 64 KB of the newest segment,
   which must be MPEG-TS with a video stream (or fMP4). Retries for 429/5xx/empty playlists. Channels failing
   twice in a row are hidden.
3. Duplicate check (below).
4. Guide update (next section).

## Guide update (part of the channel refresh)

For each channel sent to Jellyfin and each UTC day the guide hours touch (28 by default), fetch the grid if it is
missing or older than 12 hours, so the daily run always fetches afresh. Days Plex has no guide for are retried after
24 hours, failed ones after an hour.
Results are kept in `<jellyfin data>/plextv/guide.json`. The XMLTV the plugin serves merges the days, stops at the end of the guide hours, trims overlaps
and fills days without a Plex guide, and gaps of an hour or more, with placeholder entries. Then Jellyfin's
Refresh Guide is started if anything changed.

Jellyfin fills its Movies, Sports, News and For Kids sections by looking for words among a programme's categories. Plex
calls every one-off a "movie", matches included, so `shared/common/ProgrammeKinds.cs` works out the section from the channel's
name and group and the programme's genres, length and episode details. The plugin sets its guide entry in Live TV to look
for just the words it writes, because Jellyfin's defaults count "documentary" as news. Lists you have changed are left alone.

Programme pictures point at `/PlexTV/image?u=<picture>&s=<signature>` rather than at the picture's host. The plugin
fetches the picture and sends it with an image type, because some partner hosts send pictures as
`binary/octet-stream`, which Jellyfin refuses. Addresses that Plex escaped twice (`%2520` for a space) are fixed first.
The signature is made with the access key, so the endpoint only fetches pictures that are in the guide. Pictures that
are not really there are answered with 404, so Jellyfin skips them.

## Streams and recordings

The M3U lists `…/PlexTV/live/<gridKey>.ts?key=…`. When Jellyfin tunes in, the plugin gets the master playlist with
the current token, follows the best variant itself, downloads each segment, cleans its timestamps and pipes it
through Jellyfin's ffmpeg into one continuous MPEG-TS stream. If the stream breaks, it restarts with a fresh token
while keeping Jellyfin's feed alive. Because Jellyfin gets a plain TS stream, it records it like an aerial channel.

## Duplicate check

`shared/common/ChannelDedupe.cs` has no dependency on the rest of the plugin:

- `new ChannelDedupe("Plex", config, paths, services, httpFactory, logger)` - the name is the plugin's entry in the
  priority list.
- `FindSkipsAsync(channels, settings, ownTunerId, ownSchedule, ct)` reads every other tuner's channels from Jellyfin
  (`ITunerHost.GetChannels`, the cached lists from Jellyfin's last guide refresh), ranks each tuner by the priority
  list, and returns which of the plugin's channels a higher-priority tuner has working, and why. `ownSchedule` gives one
  channel's own programmes; the other copy's come from the XMLTV guides in Live TV. Programmes are compared by title
  and episode over about a day, whatever time they are on (`ScheduleCompare`).
- `Publish(channels, ownTunerId, settings)` writes the plugin's channels, check results and priority list to
  `<jellyfin data>/livetv-dedupe/<name>.json`. It includes the channels left out as duplicates (marked with `Mark`). The
  other plugins read this file instead of Jellyfin's list for that tuner, which only has what was left after the last
  check, so the result doesn't depend on which plugin refreshes first.
- `PublishSettings(settings)` updates the priority in that file as soon as the settings are saved.

The check runs at each channel refresh and again when Jellyfin reads the playlist.

To add it to another plugin: add the shared code (see the README in `shared/`), construct it with that plugin's name (`BBC`, `Pluto`), call `Publish`
after the plugin's stream checks and `FindSkipsAsync` before building its playlist, and leave the returned channels
out of the M3U and XMLTV.

## When a browser retries a channel

Browsers can't play MPEG-TS directly, so Jellyfin repackages the channel as HLS with the video copied, which costs very
little. After any playback error, Jellyfin's web player opens the stream again with video copying turned off, and
Jellyfin then re-encodes the video until the channel is closed.

For Plex channels only, the plugin has the first retry copied again. If the player then fails within a minute, it
can't play the copy, and Jellyfin re-encodes as usual; if it played for longer, it is copied again. Each decision is in
the plugin's log. The code is in `shared/common/CopyOnRetry.cs`.
