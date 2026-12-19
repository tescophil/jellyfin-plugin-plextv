# Settings

Open **Dashboard > Plugins > Plex TV**. Status, Channels and Log show by default; **Show advanced**
adds Duplicates, Lineup, Guide, Stream checks, Playback and Sources.

## Channels

The table lists every channel in Plex's lineup for your server's location. Tick or untick channels to include or
exclude them; numbers can be typed in the No. column when channel numbers are on. Changes wait for the next guide
refresh (Refresh Channels) and are listed as pending until Jellyfin picks them up. Statuses: Working, Hidden (kept
failing its check), Duplicate (left out by the duplicate check), Available (not ticked), Failing, Pending check.

## Duplicates

| Setting | Default | |
| --- | --- | --- |
| Leave out channels another tuner already has | on | |
| Priority | `BBC`, `Pluto`, `Plex` | Highest first, matched against tuner names and addresses. `*` = every other tuner. |
| Only leave a channel out when the other copy works | on | Off: a higher-priority copy always wins. |
| Name matching | Strict | Loose also ignores TV/Channel/The and allows one name to start the other. |
| Always keep / Always leave out | empty | One channel name per line. |

The list of skipped channels, with the reason for each, is at the top of the tab. Changes apply at the next
Refresh Channels.

## Lineup

Channel numbers (off, Plex's own or sequential, with an offset), group overrides (`regex => Group`) and exclude
filters for groups and channel names.

## Guide

| Setting | Default | |
| --- | --- | --- |
| Days of guide | 2 | Today first. One request per channel per day. |
| Fetch a day again after | 12 hours | Days Plex has no guide for are retried after 24 hours, failed ones after an hour. |
| Most requests a minute to Plex | 240 | Shared by guide requests and stream checks. Plex refuses more than about 500. |
| Extra pause after each guide request | 250 ms | |
| Placeholder length | 60 minutes | For channels without a Plex guide. |
| Programme pictures | on | Off makes Jellyfin's Refresh Guide much quicker on small servers. |

**Update the guide now** runs the guide task straight away.

## Stream checks

Turn checks on or off, hide failing channels, how many failures in a row before hiding (2) and how many channels are
checked at once (3). The optional ffmpeg check is slower and not needed.

## Playback

Video mode: **Copy** (default, almost no CPU) or re-encode everything to **720p** / **1080p** for servers whose
transcoder struggles when the picture size changes. **Refresh Jellyfin's guide** after each guide update (on).

## Sources

The plex.tv token endpoint, the live TV provider address (`https://epg.provider.plex.tv`), how often to get a new
token (6 hours), the User-Agent, the server URL override and a stream capture switch for troubleshooting.
**Test saved sources** gets a token, reads the channel list and one channel's guide, and shows an example stream
address (token hidden).
