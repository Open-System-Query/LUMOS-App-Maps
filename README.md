# LUMOS-App-Maps

Interactive slippy-tile maps and place search application for [LUMOS](https://github.com/Open-System-Query/LUMOS).

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)

<p>
  <img src="docs/media/preview.png" alt="LUMOS Maps" width="280" />
</p>

---

## Features

- Smooth panning and zooming over OpenStreetMap tiles with local offline tile caching.
- Place search, saved custom map pins, live location dot with accuracy ring, and one-tap **My location** centering to street level.
- Live compass heading overlay using the device magnetometer.

## Manifest

| Field | Value |
| --- | --- |
| **App ID** | `maps` |
| **Category** | Navigation |
| **Permissions** | `hardware.network`, `storage.files` |
| **SDK Services** | `Display`, `Location`, `Network`, `Sensors`, `System` |

## Storage

- `/data/lumos/map_pins.cfg`: saved places and pins
- `/data/lumos/MapTiles/`: cached map tiles

## Building

Built independently against `LUMOS.Sdk` and packaged as a `.lumos` app:

```sh
# Standalone check
dotnet build Source/LUMOS.App.Maps/LUMOS.App.Maps.csproj -c Release

# Package and install over USB
ldb pack . ./maps.lumos
ldb install ./maps.lumos
```

## License

GPL-3.0-only. See [LICENSE](LICENSE).
