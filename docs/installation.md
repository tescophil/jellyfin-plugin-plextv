# Installation

All methods need a Jellyfin restart afterwards. Each release is built for **Jellyfin 12.x** (`…​.12.zip`) and
**Jellyfin 10.11.x** (`…​.11.zip`); a build only loads on its own Jellyfin version.

## Plugin repository (recommended)

1. **Dashboard > Plugins > Repositories**, click **+**.
2. Name `Plex TV`, URL `https://raw.githubusercontent.com/tescophil/jellyfin-plugin-plextv/main/manifest.json`.
3. **Catalog**, find **Plex TV** under Live TV, install the latest version, restart Jellyfin.

## Manual install from a release

1. Download the zip for your Jellyfin from the [Releases](../../releases) page.
2. Unzip it into a new folder in Jellyfin's plugins directory, e.g. on Debian:

   ```bash
   sudo mkdir -p "/var/lib/jellyfin/plugins/Plex TV_1.0.0.12"
   sudo unzip plex-tv_1.0.0.12.zip -d "/var/lib/jellyfin/plugins/Plex TV_1.0.0.12"
   sudo chown -R jellyfin:jellyfin "/var/lib/jellyfin/plugins/Plex TV_1.0.0.12"
   sudo systemctl restart jellyfin
   ```

   Docker: the plugins directory is `/config/plugins/`. Windows: `%ProgramData%\Jellyfin\Server\plugins\`.

## Build from source

Needs the .NET 10 SDK. Clone with `git clone --recurse-submodules`, because part of the code is in the shared repo in
`shared/`.

```bash
./build.sh 1.0.0.12 12      # Jellyfin 12.x
./build.sh 1.0.0.11 10.11   # Jellyfin 10.11.x
```

The zip and an unpacked folder land in `dist/`.

## First run

On startup the plugin adds the tuner **Plex TV (plugin)** and its guide to **Dashboard > Live TV**, then the task
**Refresh Plex TV channels and check streams** fetches and checks the channels, then fetches the guide.
The first guide fetch takes a few minutes (one request per channel per day, paced). Open **Dashboard > Plugins >
Plex TV** (or the Plex TV entry in the dashboard menu) to watch progress.

If Jellyfin can't reach itself at its local address (some Docker or reverse proxy setups), set **Server URL
override** on the Sources tab (Show advanced).
