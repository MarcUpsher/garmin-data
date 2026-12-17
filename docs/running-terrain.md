# Local running terrain data

Garmin samples ground elevation in British National Grid coordinates. © Environment Agency copyright and/or database right 2022. The data is available under the Open Government Licence. [Environment Agency 2022 composite 1 m DTM](https://www.data.gov.uk/dataset/01b3ee39-da3f-47b6-83da-dc98e73a461f/lidar-composite-dtm-2022-1m)

Download the public GeoTIFF ZIPs for the required 5 km grid tiles and the Ordnance Survey OSTN15 grid, which PROJ distributes under BSD-2-Clause. Python 3.11+ with NumPy, Pillow and pyproj can prepare the files. The converter preserves the original 1 m heights and verifies its interpolated OSTN15 projection against PROJ to within 2 cm at the projection grid cell centers. [OSTN15 grid](https://cdn.proj.org/uk_os_OSTN15_NTv2_OSGBtoETRS.tif) · [OSTN15 license](https://cdn.proj.org/uk_os_README.txt)

```sh
python scripts/prepare-running-terrain.py \
  --ostn15-grid /path/to/uk_os_OSTN15_NTv2_OSGBtoETRS.tif \
  --output /path/to/new-terrain-directory \
  /path/to/terrain-tile-zips/*.zip
```

Keep the source files and generated directory outside the repository. Scoring requires only the generated directory and the .NET runtime. GPS traces stay on the scoring machine. A missing terrain cell produces a missing factor. The ground model can miss raised running surfaces such as bridges.

## Container setup

Set `GARMIN_TERRAIN_HOST_DIRECTORY` in the ignored `.env` file to the absolute path of the prepared directory containing `manifest.json`. Append `:compose.terrain.yaml` to your active `COMPOSE_FILE`. Compose mounts the directory read-only at `/terrain` and sets `GARMIN_TERRAIN_DIRECTORY` in the container. Without the overlay, Compose passes an empty runtime path and starts without terrain.

```dotenv
COMPOSE_FILE=compose.yaml:compose.terrain.yaml
GARMIN_TERRAIN_HOST_DIRECTORY=/absolute/path/to/prepared/terrain
```

Preserve any Linux or Bluetooth overlays already in `COMPOSE_FILE`. For a native app process, set `GARMIN_TERRAIN_DIRECTORY` directly to the prepared directory.
