# Settings

Open **Dashboard > Plugins > Plex TV**. Status, Channels and Log show by default; **Show advanced**
adds Duplicates, Lineup, Guide, Stream checks, Playback and Sources.

## Channels

The table lists every channel in the lineups of your regions, and with All regions on, the channels of every known
region (Available until ticked); the Region column and filter show which lineup listed each one. Tick or untick channels to include or
exclude them; numbers can be typed in the No. column when channel numbers are on. Changes wait for the next guide
refresh (Refresh Channels) and are listed as pending until Jellyfin picks them up. Statuses: Working, Hidden (kept
failing its check), Duplicate (left out by the duplicate check), Available (not ticked), Failing, Pending check.

## Duplicates

| Setting | Default | |
| --- | --- | --- |
| Leave out duplicate channels | on | |
| Priority | `BBC`, `Pluto`, `Plex`, `Samsung` | Highest first, matched against tuner names and addresses. `*` = every other tuner. |
| Only leave a channel out when the other copy works | on | Off: a higher-priority copy always wins. |
| Name matching | Strict | Loose also ignores TV/Channel/The and allows one name to start the other. |
| Also compare programmes to find duplicates under other names | on | Similar name and 70% or more of the programmes the same, at any time: left out. The same name is always a duplicate. Two Plex TV channels whose names share a word are the same channel when 90% or more of their programmes are the same at the same times: one that works is kept. |
| Always keep / Always leave out | empty | One channel name per line. |

The list of skipped channels, with the reason for each, is at the top of the tab. Changes apply at the next
Refresh Channels.

## Lineup

**Your regions**, one per line: `local` (this server's location, the default) or `code,ip-address` for another
country, e.g. `uk,81.2.69.142`. Plex picks the lineup, and whether its channels may play, by the address, so the
plugin sends that address (as `X-Forwarded-For`) when it reads that region's lineup and opens its channels'
playlists. Channels of your regions are included by default.

**All regions** (on by default) also lists the channels of every known region (Sources tab) as Available. A channel
in several lineups is listed once, under the first region that has it.

Also on this tab: channel numbers (off, Plex's own or sequential, with an offset), group overrides (`regex => Group`) and exclude
filters for groups and channel names.

## Guide

| Setting | Default | |
| --- | --- | --- |
| Hours of guide | 28 | From now. Plex sends its guide by UTC day: one request per channel for each day the hours touch. |
| Most requests a minute to Plex | 120 | Shared by guide requests and stream checks. Plex says its limit is about 500, but has been seen refusing at about 200. While someone is watching, stream checks use at most 60. |
| Extra pause after each guide request | 250 ms | |
| Placeholder length | 60 minutes | For channels without a Plex guide. |
| Programme pictures | on | Off makes Jellyfin's Refresh Guide much quicker on small servers. |

## Stream checks

Turn checks on or off, hide failing channels, how many failures in a row before hiding (2) and how many channels are
checked at once (3). The optional ffmpeg check is slower and not needed.

**Make the first open of each channel fast** (on): the check also saves the details Jellyfin needs before it plays a channel. The
first check takes a few MB of each channel and is slower, because Plex limits the number of requests; after that only new ones and
those Jellyfin has cleared out (after 30 days at most). Left to the next check while somebody is watching a Plex channel.

## Playback

Video mode: **Copy** (default, almost no CPU) or re-encode everything to **720p** / **1080p** for servers whose
transcoder struggles when the picture size changes. **Refresh Jellyfin's guide** after each guide update (on).

**Stop transcodes this server can't keep up with** (on): when Jellyfin transcodes a channel for a player and falls more than four seconds
behind real time with the CPU fully used, the plugin stops that transcode and shows the viewer a message. It remembers this until
Jellyfin's transcoding settings change: for a week for pictures larger than 1080p (then for all channels with the same kind of picture), and for an hour for others.
The Log tab says when it happens and how fast the transcode was.

## Sources

The known regions (`code,ip-address` per line; blank uses the built-in list of 17 countries), the plex.tv token endpoint, the live TV provider address (`https://epg.provider.plex.tv`), how often to get a new
token (6 hours), the User-Agent, the server URL override and a stream capture switch for troubleshooting.
**Test saved sources** gets a token, reads the channel list and one channel's guide, and shows an example stream
address (token hidden).
