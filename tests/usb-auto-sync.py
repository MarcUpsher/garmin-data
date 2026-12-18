"""Run after dotnet build apps/Garmin.Api. Uses only a temporary database and watch."""
import json
import os
from pathlib import Path
import struct
import subprocess
import tempfile
import time
from urllib.request import Request, urlopen

API = Path(__file__).resolve().parents[1] / "apps/Garmin.Api/bin/Debug/net10.0/Garmin.Api.dll"


def workout():
    # Minimal FIT file with an activity file ID and a running session.
    data = bytes.fromhex("40 00 00 0000 02 000100 010284 00 04 ff00 "
                         "41 00 00 1200 02 050100 060100 01 01 00")
    body = struct.pack("<BBHI4s", 12, 32, 100, len(data), b".FIT") + data
    crc = 0
    for byte in body:
        crc ^= byte
        for _ in range(8):
            crc = (crc >> 1) ^ (0xA001 if crc & 1 else 0)
    return body + struct.pack("<H", crc)


def wait_for(predicate):
    for _ in range(60):
        if result := predicate():
            return result
        time.sleep(.25)
    raise TimeoutError("Timed out waiting for USB worker")


def check(root):
    mount = root / "media"
    mount.mkdir()
    watch = mount / "watch"
    db = root / "test.db"
    outcome = root / "test.db.usb-sync.json"
    log = root / "test.log"
    env = dict(os.environ, GARMIN_DB_PATH=str(db), GARMIN_WATCH_ROOTS=str(mount),
               GARMIN_USB_AUTO_SYNC="true", GARMIN_TERRAIN_DIRECTORY="",
               ASPNETCORE_URLS="http://127.0.0.1:0")
    with log.open("w") as output:
        api = subprocess.Popen(["dotnet", str(API)], cwd=root, env=env,
                               stdout=output, stderr=subprocess.STDOUT)
    try:
        wait_for(lambda: "Now listening on:" in log.read_text())
        base = log.read_text().split("Now listening on: ")[1].split()[0]

        def request(path, method="GET"):
            with urlopen(Request(base + path, method=method), timeout=10) as response:
                return json.load(response)

        folder = watch / "GARMIN/Activity"
        folder.mkdir(parents=True)
        (folder / "test.fit").write_bytes(workout())
        # No HTTP requests before the first automatic import.
        wait_for(outcome.exists)
        first = json.loads(outcome.read_text())
        assert first["Automatic"] and first["Imported"] == 1 and first["Status"] == "success", first
        time.sleep(7)
        assert json.loads(outcome.read_text()) == first
        assert request("/api/sync", "POST")["skipped"] == 1
        manual = request("/api/sync/usb")["last"]
        assert not manual["automatic"]
        watch.rename(root / "detached")
        time.sleep(7)
        (root / "detached").rename(watch)
        wait_for(lambda: request("/api/sync/usb")["last"]["automatic"])
        last = request("/api/sync/usb")["last"]
        assert last["imported"] == 0 and last["status"] == "success", last
        assert request("/api/activities")["totalCount"] == 1
        print("Passed unattended import, idle mount, manual sync, reconnect and deduplication")
    except Exception:
        print(log.read_text()[-1200:])
        raise
    finally:
        api.terminate()
        api.wait(timeout=15)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        check(Path(tmp))
