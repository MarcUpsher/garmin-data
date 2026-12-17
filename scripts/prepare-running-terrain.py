#!/usr/bin/env python3
"""Convert local Environment Agency 2022 DTM tiles to Garmin's offline terrain grid."""

import argparse
import hashlib
from io import BytesIO
import json
from pathlib import Path
from zipfile import ZipFile

import numpy as np
from PIL import Image
from pyproj import datadir, network
from pyproj.enums import TransformDirection
from pyproj.transformer import TransformerGroup


TILE_SIZE = 5000
PROJECTION_STEP = 0.0002
MAXIMUM_PROJECTION_ERROR_METERS = 0.02
OSTN15_GRID = "uk_os_OSTN15_NTv2_OSGBtoETRS.tif"


def read_tile(archive):
    with ZipFile(archive) as zipped:
        members = [name for name in zipped.namelist() if name.lower().endswith(".tif")]
        if len(members) != 1 or not members[0].lower().endswith("_dtm_1m.tif"):
            raise ValueError(f"{archive.name} must contain exactly one 1 m DTM GeoTIFF")
        with Image.open(BytesIO(zipped.read(members[0]))) as image:
            column, row, _, west, north, _ = image.tag_v2[33922]
            dx, dy, _ = image.tag_v2[33550]
            keys = image.tag_v2[34735][4:]
            geokeys = {key: value for key, location, count, value in zip(
                keys[::4], keys[1::4], keys[2::4], keys[3::4]
            ) if location == 0 and count == 1}
            if (image.mode != "F" or image.size != (TILE_SIZE, TILE_SIZE)
                    or (column, row, dx, dy) != (0, 0, 1, 1)
                    or (geokeys.get(3072), geokeys.get(1025)) != (27700, 1)
                    or west % TILE_SIZE or north % TILE_SIZE):
                raise ValueError(f"{archive.name} must be a 1 m EPSG:27700 terrain tile")
            return int(west), int(north) - TILE_SIZE, np.asarray(image, dtype="<f4")


def prepare_projection(transform, west, south):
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


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ostn15-grid", type=Path, required=True, help=f"path to the local {OSTN15_GRID}")
    parser.add_argument("--output", type=Path, required=True, help="new directory outside the repository")
    parser.add_argument("tiles", type=Path, nargs="+", help="local ZIP files from the Environment Agency 2022 1 m DTM")
    args = parser.parse_args()
    grid = args.ostn15_grid.resolve()
    if grid.name != OSTN15_GRID or not grid.is_file():
        parser.error(f"--ostn15-grid must point to a local {OSTN15_GRID}")

    output = args.output.resolve()
    if output.is_relative_to(Path(__file__).resolve().parents[1]):
        parser.error("--output must be outside the repository")
    network.set_network_enabled(False)
    datadir.append_data_dir(str(grid.parent))
    group = TransformerGroup("EPSG:4326", "EPSG:27700", always_xy=True)
    if not group.best_available or OSTN15_GRID not in group.transformers[0].definition:
        parser.error("PROJ could not select the local OSTN15 transformation")

    output.mkdir(parents=True)
    entries = []
    hashes = [file_hash(grid)]
    seen = set()
    for archive in sorted(args.tiles):
        west, south, heights = read_tile(archive)
        if (west, south) in seen:
            parser.error("duplicate input terrain tile")
        seen.add((west, south))
        metadata, projected, error = prepare_projection(group.transformers[0], west, south)
        stem = f"{west}_{south}"
        height_path = output / f"{stem}.dtm"
        projection_path = output / f"{stem}.projection"
        heights.tofile(height_path)
        projected.tofile(projection_path)
        hashes.extend([file_hash(height_path), file_hash(projection_path)])
        entries.append(metadata)
        print(f"Converted tile {len(entries)}. Projection check max error {error:.4f} m.")

    fingerprint_input = {"files": sorted(hashes), "tiles": sorted(entries, key=lambda t: (t["West"], t["South"]))}
    source_fingerprint = hashlib.sha256(json.dumps(fingerprint_input, sort_keys=True).encode("ascii")).hexdigest()
    manifest = {
        "FormatVersion": 1,
        "DataVersion": f"ea-dtm-2022-1m-ostn15-grid-v1-{source_fingerprint}",
        "TileSize": TILE_SIZE,
        "Tiles": entries,
    }
    pending_manifest = output / "manifest.json.tmp"
    pending_manifest.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    pending_manifest.replace(output / "manifest.json")


if __name__ == "__main__":
    main()
