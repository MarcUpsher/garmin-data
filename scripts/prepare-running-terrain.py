#!/usr/bin/env python3
"""Convert local Environment Agency or FABDEM tiles to Garmin's offline terrain grid."""

import argparse
import hashlib
from io import BytesIO
import json
from pathlib import Path
from zipfile import ZipFile

import numpy as np
from PIL import Image


TILE_SIZE = 5000
PROJECTION_STEP = 0.0002
MAXIMUM_PROJECTION_ERROR_METERS = 0.02
OSTN15_GRID = "uk_os_OSTN15_NTv2_OSGBtoETRS.tif"
ARCSECONDS_PER_DEGREE = 3600
FABDEM_NOTICE = """FABDEM V1-2, University of Bristol, https://doi.org/10.5523/bris.s5hqmjcdj8yo2ibzi9b4ew3sn
CC BY-NC-SA 4.0, https://creativecommons.org/licenses/by-nc-sa/4.0/
Converted from GeoTIFF to little-endian Float32 cells without changing the elevations.

FABDEM is produced using Copernicus WorldDEM-30 © DLR e.V. 2010-2014 and © Airbus Defence and Space GmbH
2014-2018 provided under COPERNICUS by the European Union and ESA; all rights reserved.
The organisations in charge of the Copernicus programme by law or by delegation do not incur any liability
for any use of the Copernicus WorldDEM-30.
"""


def geokeys(image):
    keys = image.tag_v2[34735][4:]
    return {key: value for key, location, count, value in zip(
        keys[::4], keys[1::4], keys[2::4], keys[3::4]
    ) if location == 0 and count == 1}


def read_tile(archive):
    with ZipFile(archive) as zipped:
        members = [name for name in zipped.namelist() if name.lower().endswith(".tif")]
        if len(members) != 1 or not members[0].lower().endswith("_dtm_1m.tif"):
            raise ValueError(f"{archive.name} must contain exactly one 1 m DTM GeoTIFF")
        with Image.open(BytesIO(zipped.read(members[0]))) as image:
            column, row, _, west, north, _ = image.tag_v2[33922]
            dx, dy, _ = image.tag_v2[33550]
            keys = geokeys(image)
            if (image.mode != "F" or image.size != (TILE_SIZE, TILE_SIZE)
                    or (column, row, dx, dy) != (0, 0, 1, 1)
                    or (keys.get(3072), keys.get(1025)) != (27700, 1)
                    or west % TILE_SIZE or north % TILE_SIZE):
                raise ValueError(f"{archive.name} must be a 1 m EPSG:27700 terrain tile")
            return int(west), int(north) - TILE_SIZE, np.asarray(image, dtype="<f4")


def read_fabdem_tile(path):
    with Image.open(path) as image:
        column, row, _, west, north, _ = image.tag_v2[33922]
        dx, dy, _ = image.tag_v2[33550]
        keys = geokeys(image)
        size = ARCSECONDS_PER_DEGREE
        south = north - 1
        ns = "S" if south < 0 else "N"
        ew = "W" if west < 0 else "E"
        filename = f"{ns}{abs(int(south)):02d}{ew}{abs(int(west)):03d}_FABDEM_V1-2.tif"
        if (image.mode != "F" or image.size != (size, size) or (column, row) != (0, 0)
                or not (abs(dx * size - 1) < 1e-9 and abs(dy * size - 1) < 1e-9)
                or (keys.get(2048), keys.get(1025)) != (4326, 2)
                or west % 1 or north % 1 or path.name != filename):
            raise ValueError(f"{path.name} must be an original FABDEM V1-2 one-arcsecond GeoTIFF")
        return int(west) * size, int(south) * size, np.asarray(image, dtype="<f4")


def prepare_projection(transform, west, south):
    from pyproj.enums import TransformDirection

    edges = np.linspace(0, TILE_SIZE, 101)
    low, high = np.zeros_like(edges), np.full_like(edges, TILE_SIZE)
    east = west + np.concatenate((edges, edges, low, high))
    north = south + np.concatenate((low, high, edges, edges))
    lon, lat = transform.transform(east, north, direction=TransformDirection.INVERSE, errcheck=True)
    first_lon = float(np.floor(lon.min() / PROJECTION_STEP) * PROJECTION_STEP - PROJECTION_STEP)
    first_lat = float(np.floor(lat.min() / PROJECTION_STEP) * PROJECTION_STEP - PROJECTION_STEP)
    cols = int(np.ceil((lon.max() - first_lon) / PROJECTION_STEP)) + 2
    rows = int(np.ceil((lat.max() - first_lat) / PROJECTION_STEP)) + 2
    grid_lon, grid_lat = np.meshgrid(
        first_lon + PROJECTION_STEP * np.arange(cols),
        first_lat + PROJECTION_STEP * np.arange(rows),
    )
    projected = np.stack(transform.transform(grid_lon, grid_lat, errcheck=True), axis=-1).astype("<f8")
    # Check the interpolated coordinates halfway between nodes against direct PROJ.
    expected = np.stack(transform.transform(
        grid_lon[:-1, :-1] + PROJECTION_STEP / 2,
        grid_lat[:-1, :-1] + PROJECTION_STEP / 2, errcheck=True,
    ), axis=-1)
    interpolated = (projected[:-1, :-1] + projected[1:, :-1] + projected[:-1, 1:] + projected[1:, 1:]) / 4
    error = np.linalg.norm(expected - interpolated, axis=-1).max()
    if error > MAXIMUM_PROJECTION_ERROR_METERS:
        raise ValueError(f"OSTN15 interpolation error {error:.3f} m exceeds limit")

    return {
        "West": west, "South": south, "FirstLongitude": first_lon, "FirstLatitude": first_lat,
        "Step": PROJECTION_STEP, "Columns": cols, "Rows": rows,
    }, projected, error


def file_hash(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def ostn15_transform(grid):
    from pyproj import datadir, network
    from pyproj.transformer import TransformerGroup

    network.set_network_enabled(False)
    datadir.append_data_dir(str(grid.parent))
    group = TransformerGroup("EPSG:4326", "EPSG:27700", always_xy=True)
    if not group.best_available or OSTN15_GRID not in group.transformers[0].definition:
        raise ValueError("PROJ could not select the local OSTN15 transformation")
    return group.transformers[0]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", choices=("ea-dtm", "fabdem"), default="ea-dtm")
    parser.add_argument("--ostn15-grid", type=Path, help=f"path to the local {OSTN15_GRID} for EA data")
    parser.add_argument("--output", type=Path, required=True, help="new directory outside the repository")
    parser.add_argument("tiles", type=Path, nargs="+", help="local EA DTM ZIPs or extracted FABDEM GeoTIFFs")
    args = parser.parse_args()
    output = args.output.resolve()
    if output.is_relative_to(Path(__file__).resolve().parents[1]):
        parser.error("--output must be outside the repository")

    fabdem = args.source == "fabdem"
    transform = None
    hashes = []
    if not fabdem:
        grid = args.ostn15_grid
        if grid is None or grid.name != OSTN15_GRID or not grid.is_file():
            parser.error(f"--ostn15-grid must point to a local {OSTN15_GRID}")
        transform = ostn15_transform(grid.resolve())
        hashes.append(file_hash(grid))

    output.mkdir(parents=True)
    entries = []
    seen = set()
    read = read_fabdem_tile if fabdem else read_tile
    for source in sorted(args.tiles):
        west, south, heights = read(source)
        if (west, south) in seen:
            parser.error("duplicate input terrain tile")
        seen.add((west, south))
        stem = f"{west}_{south}"
        height_path = output / f"{stem}.dtm"
        heights.tofile(height_path)
        hashes.append(file_hash(height_path))
        if fabdem:
            metadata = {"West": west, "South": south}
            print(f"Converted FABDEM tile {len(entries) + 1}.")
        else:
            metadata, projected, error = prepare_projection(transform, west, south)
            projection_path = output / f"{stem}.projection"
            projected.tofile(projection_path)
            hashes.append(file_hash(projection_path))
            print(f"Converted tile {len(entries) + 1}. Projection check max error {error:.4f} m.")
        entries.append(metadata)

    fingerprint_input = {"files": sorted(hashes), "tiles": sorted(entries, key=lambda t: (t["West"], t["South"]))}
    source_fingerprint = hashlib.sha256(json.dumps(fingerprint_input, sort_keys=True).encode("ascii")).hexdigest()
    version = "fabdem-v1-2-wgs84-grid-v1" if fabdem else "ea-dtm-2022-1m-ostn15-grid-v1"
    manifest = {
        "FormatVersion": 2 if fabdem else 1,
        "DataVersion": f"{version}-{source_fingerprint}",
        "TileSize": ARCSECONDS_PER_DEGREE if fabdem else TILE_SIZE,
        "Tiles": entries,
    }
    if fabdem:
        (output / "NOTICE.txt").write_text(FABDEM_NOTICE, encoding="utf-8")
    pending_manifest = output / "manifest.json.tmp"
    pending_manifest.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    pending_manifest.replace(output / "manifest.json")


if __name__ == "__main__":
    main()
