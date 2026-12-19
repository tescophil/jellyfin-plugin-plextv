# Plex TV for Jellyfin

<p align="center"><img src="assets/logo.png" alt="Jellyfin Plex TV plugin logo" width="480"></p>

<p align="center"><a href="https://jellywatch.app/hub/plex-tv"><img src="https://jellywatch.app/hub/plex-tv/badge.svg" alt="Listed on JellyWatch Hub"></a></p>

A Jellyfin plugin that puts Plex's free live TV channels into Jellyfin Live TV, with a guide, recordings that work
like any other Live TV channel, and **a check that each channel really streams video** before it shows up.
It also **leaves out channels your other tuners already have** (for example the BBC and Pluto TV plugins), so the
guide doesn't list the same channel twice.

It is built on the same design as the [Pluto TV plugin](https://github.com/tescophil/jellyfin-plugin-plutotv).

## What it does

- **One-click setup.** Install the plugin and restart Jellyfin. The plugin adds its own M3U tuner and XMLTV guide
  to Live TV, fetches the channels, checks them and loads the guide by itself.
- **Signs in anonymously.** Plex's free channels need a token; the plugin gets an anonymous one from plex.tv and
  renews it every few hours (6 by default). No Plex account is needed.
- **Your country's lineup, and others too.** Plex picks the channels from the address your server connects from, so
  a UK server gets the UK lineup. Like the Pluto TV plugin you can add other countries (Lineup tab, Show advanced),
  and by default the channels of 17 known countries are listed as Available to tick. DRM-protected channels are
  left out because they can't be repackaged.
- **Records natively.** Each channel in the playlist points back at the plugin, which follows Plex's HLS stream
  itself and hands Jellyfin one continuous MPEG-TS feed through Jellyfin's own ffmpeg (copy, or re-encode to a fixed
  720p/1080p). Jellyfin sees an ordinary TS tuner, so live viewing, pausing and recording all work; there is no HLS
  pass-through.
- **A guide that doesn't hammer Plex.** Plex serves its guide one channel and one day per request. The plugin keeps
  what it fetched, and each channel refresh (at startup and daily at 4am) only fetches days that are missing or old, paced to stay well under Plex's rate limit. Channels Plex has no
  guide for (it answers 404) get **placeholder entries** named after the channel, so they still appear in the guide
  and can be recorded by time.
- **Stream health checks.** The task **Refresh Plex TV channels and check streams** (at startup and every day at
  4am) reads each channel's playlists and the start of its newest segment, and confirms a real video stream is
  flowing. Channels that keep failing are hidden, and come back on their own when they work again. If most checks
  fail with network or rate-limit errors, nothing is hidden (it's the connection, not the channels).
- **Duplicate check.** At each refresh the plugin reads the channels Jellyfin already has from your other tuners and
  leaves matches out of the Plex playlist and guide before Jellyfin imports them. Other tuners' channels are never
  touched. See [Duplicate check](#duplicate-check).
- **The same settings page as the Pluto TV plugin**: Status (what's streaming, who's watching, recordings), a
  channel manager with logos, filters, numbering and include/exclude ticks, a Duplicates tab listing every channel
  left out and why, a live activity log, and advanced tabs for the lineup, guide, stream checks, playback and
  data sources.

## Duplicate check

The duplicate check is a self-contained file, [`Shared/ChannelDedupe.cs`](Jellyfin.Plugin.PlexTV/Shared/ChannelDedupe.cs),
written so the same file can be dropped into the BBC and Pluto TV plugins.

- **Priority.** Each plugin has a priority list, highest first. The default is `BBC`, `Pluto`, `Plex`. Each line is
  matched against a tuner's name and address in Jellyfin's Live TV settings. A line `*` stands for every tuner not
  named; without one, unnamed tuners (an aerial tuner, a plain M3U) rank above everything.
- **The rule.** A plugin only leaves a channel out when a **higher-priority** source has a **working** copy of it.
  So with the default list the BBC plugin keeps everything, Pluto leaves out what BBC has working, and Plex leaves out
  what BBC or Pluto has working. If the higher copy stops working, the lower one is kept at the next refresh.
- **"Working"** comes from the other plugin's own stream checks when it shares them (each plugin using the shared
  file writes its results to `<jellyfin data>/livetv-dedupe/`), and otherwise from a quick probe of the other copy's
  stream. You can turn the working check off, so a higher-priority copy always wins.
- **Matching** is by cleaned-up name (case, accents, punctuation and endings such as HD, UK, FHD ignored; `&` reads
  as "and") or by guide id (tvg-id, call sign, Plex's channel slug). **Loose** matching also ignores filler words such
  as TV, Channel and The, and lets one name be the start of the other.
- **Always keep / always skip** lists override the check for single channels.
- The **Duplicates** tab (Show advanced) lists every channel left out, which tuner has it, what matched and how it was found to work,
  plus channels that were kept because the other copy didn't work.

## Screenshots

### Status tab

![Status tab: counters, Streaming now with two Plex channels being watched, and the channel cards with last streamed and times streamed](docs/images/status-tab.png)

### Channels tab

![Channels tab: totals including channels left out as duplicates, last refresh and the channel table filtered to Working channels](docs/images/channels-tab.png)

## Requirements

- **Jellyfin 12.x or 10.11.x.** Each release has two builds; the plugin repository picks the right one.
- Plex's free channels must be available where the server is.

## Install

1. **Dashboard > Plugins > Repositories**, click **+**, name `Plex TV`, URL
   `https://raw.githubusercontent.com/tescophil/jellyfin-plugin-plextv/main/manifest.json`.
2. **Catalog**, find **Plex TV** under Live TV, install it, and restart Jellyfin.

That's all: the plugin adds itself to Live TV, and within a few minutes the channels and guide appear. Manual install
and building from source are in [docs/installation.md](docs/installation.md).

## Documentation

- [Installation](docs/installation.md)
- [Settings](docs/configuration.md)
- [How it works](docs/how-it-works.md): Plex endpoints, token, guide cache, streams and the duplicate check
- [Releasing](docs/releasing.md)

## Disclaimer

This plugin is not affiliated with, endorsed by or supported by Plex, Inc. It uses Plex's public free live TV
service as its web app does. Plex can change or withdraw that service at any time.

## Licence

MIT, see [LICENSE](LICENSE).
