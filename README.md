# Jellyfin Broadcast Box plugin

A private Jellyfin 12 plugin for publishing selected local Jellyfin media to [Broadcast Box](https://github.com/Glimesh/broadcast-box) over FFmpeg WHIP.

The implementation plan is in [PLAN.md](PLAN.md). Administrators configure the WHIP endpoint in the plugin settings and control a broadcast from a video's **More → Broadcast** menu.

## Requirements

- Jellyfin 12 with the matching `Jellyfin.Controller` and `Jellyfin.Model` package version.
- .NET SDK 10 to build.
- Jellyfin's configured FFmpeg must provide `whip`, `libx264`, and `libopus`. Subtitle burn-in also needs the `subtitles` filter (libass) and fonts available to the Jellyfin process. Embedded text tracks use Jellyfin's configured FFprobe.
- A configured Broadcast Box WHIP endpoint and publisher token.

## Verify FFmpeg

Run the configured binary on the Jellyfin host/container:

```sh
ffmpeg -hide_banner -formats | grep -i whip
ffmpeg -hide_banner -encoders | grep -E 'libx264|libopus'
ffmpeg -hide_banner -h filter=subtitles
```

## Development

```sh
dotnet restore
dotnet build --configuration Release
dotnet run --configuration Release --project tests/MediaFeedSmokeTest.csproj
```

## Install through Jellyfin

In Dashboard → Plugins → Repositories, add this repository URL:

```text
https://raw.githubusercontent.com/kasama-jay/jellyfin-plugin-broadcast-box/main/manifest.json
```

Refresh the catalog, then install **Broadcast Box** from the plugin list. The catalog pins each release ZIP with an MD5 checksum.

## Manual installation

Build and publish the plugin:

```sh
dotnet publish Jellyfin.Plugin.BroadcastBox.csproj --configuration Release --output ./dist
```

Copy the **contents** of `dist/` (including `Jellyfin.Plugin.BroadcastBox.dll` and `meta.json`) to a new subdirectory of Jellyfin's plugins directory, then restart Jellyfin. For example:

```sh
install -d /var/lib/jellyfin/plugins/BroadcastBox
install -m 0644 ./dist/Jellyfin.Plugin.BroadcastBox.dll ./dist/meta.json /var/lib/jellyfin/plugins/BroadcastBox/
```

The local manifest is [`meta.json`](meta.json): it declares the plugin GUID, version, Jellyfin 12 ABI (`12.0.0.0`), and assembly. [`build.yaml`](build.yaml) is the source metadata for eventual Jellyfin plugin-repository/catalog packaging; it is not needed for manual installation.

After restart, configure the WHIP URL in Dashboard → Plugins → Broadcast Box. Select the version and subtitle (or **Off**) in the video's Item view, then open **More → Broadcast** and click **Play**. Open the viewer link. **Pause** repeats the last frame with silent audio while the same publisher stays connected. **Resume** picks up the source where it paused. **Stop** ends the broadcast, including while paused.

## Security and limitations

- Controls require Jellyfin's `RequiresElevation` policy.
- The Jellyfin item UUID is used as the Broadcast Box publisher token and viewer path. It is not a separate secret.
- One local filesystem video is supported at a time. The publisher transcodes to H.264/Opus at 30 fps with fixed 720p or 1080p presets. Pause keeps the publisher and its network connection running; it is not a low-CPU mode.
- The selected embedded or local external text subtitle is burned into the video for all viewers. Change the selection in the Item view before starting a new broadcast. Bitmap tracks such as PGS and VobSub are not supported.
- Queues, HDR/tone mapping, remote media, live TV, and hardware encoder profiles are not supported.

Do not commit Jellyfin configuration, Broadcast Box tokens, or generated plugin artifacts.
