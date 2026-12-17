# Imports and recovery

For mounted paths and existing database setup in Docker, see [Docker setup](docker.md).
Command-line import tools run directly on the host.

## Sync a watch over USB

Connect the watch, choose file-transfer mode if prompted, and wait for Linux to mount it. Then click
**Sync watch** in the application. The API looks for `GARMIN/Activity` in common removable-media and
GVFS mount locations, imports new FIT files, and skips unchanged files using the local device file
index and content hashes. After importing activities and wellness, sync recovers missing activity
step totals for the Movement trend and rebuilds running performance efforts. Toasts show progress
through each stage. The operating system must mount the watch before the importer can read it.

## Sync new workouts and watch data over Bluetooth

With the Linux Bluetooth helper configured, unplug the watch and click **Sync watch**. The app
downloads activity, monitoring and metrics FIT files that the paired watch lists.
Workouts appear in Activities, and the watch data refreshes Daily Health and Trends. This works
locally without a Garmin account or internet. Use USB to import older workouts and fill gaps.

If the watch is connected to your phone, temporarily turn off the phone's Bluetooth before
retrying. On the Forerunner 55, **Phone → Pair Phone** makes the watch discoverable if needed.
Sync leaves files on the watch. It skips workouts already downloaded over Bluetooth when their
file listing is unchanged. The importer also deduplicates identical workout and wellness FITs
already imported via USB. Recovery of older days depends on which files are still available.

## Pull daily steps from Garmin Connect

Create a [Garmin Connect Personal API key](https://connect.garmin.com/app/settings/personalApiToken)
and save just the key in `garmin-connect.key` beside the app's SQLite database. For a Docker bind
mount, put it in the host directory configured as `GARMIN_DATA_DIRECTORY`. Restrict the file to
the user running the app (`chmod 600 garmin-connect.key`). Replace the file when the key expires.
The app reads the file on each sync, so adding or replacing it takes effect without a restart.

With a key configured, **Sync watch** can also check the most recent 90 calendar days, including today, for daily totals Garmin
Connect has received. It can do this even while the watch is unplugged. Existing export totals
take precedence. Connect totals fill gaps and stay separate from the watch counters, so a day is
never counted twice. Today's figures can still change as the watch and Garmin Connect catch up.
If the API is unavailable, a mounted watch still imports and trends still rebuild.

## Update cached performance efforts

Open **Trends → Performance** and click **Update efforts** to calculate or rebuild cached running
efforts for existing activities whenever you want to refresh them between watch syncs. The
algorithm version is stored with the results so they can be rebuilt when the calculation changes.
Recorded full-distance efforts prefer elapsed time so pauses are counted consistently with rolling
efforts; timer time is used only when the export has no elapsed duration.

## Restore data from a Garmin Connect export

Open **Data & Imports** to idempotently import sleep, daily wellness and VO₂ Max history. For a
full activity rebuild, catalog the archive FIT files and create a new database first. The activity
importer expects an empty activity table; review its output before switching `GARMIN_DB_PATH` to
the rebuilt database. Then run the wellness import against that database as well. The full-export
workflow and options are documented in the command examples below.

The wellness importer reads stress from Garmin's `TOTAL` daily aggregate, respiration from the
average waking value, hydration in millilitres, and Body Battery from its named daily statistics.
Ascending/descending floor measurements are stored in metres. Imported daily records carry a parser
version; importing the same export repairs records from an older parser without changing their IDs.
Data & Imports indicates when this is needed.

Sleep trends use measured deep/light sleep plus REM where recorded. Missing, invalid and zero-duration
nights are excluded from averages and counted separately. Earlier devices with no REM measurement
still contribute their measured deep/light sleep; missing REM is displayed as unavailable.

## Import data from the command line

All commands below run from the repository root. Imports use the same default SQLite database as
the API unless `--database` is supplied.

Import a Garmin Connect activity CSV (summary values only; no record samples or lap splits):

```sh
dotnet run --project tools/Garmin.Import -- /path/to/Activities.csv
```

Import FIT files from a directory or mounted watch:

```sh
dotnet run --project tools/Garmin.Import -- /path/to/GARMIN
```

Catalog FIT files in Garmin Connect ZIP archives without extracting all of them to disk:

```sh
dotnet run --project tools/Garmin.Import -- catalog-fit \
  /path/to/DI_CONNECT/DI-Connect-Uploaded-Files \
  --output /path/to/garmin-fit-catalog.csv
```

Rebuild activities from a full Garmin Connect export. Use a new database path first, inspect the
reported counts, and only then decide whether to replace an existing database:

```sh
dotnet run --project tools/Garmin.Import -- import-garmin-export /path/to/DI_CONNECT \
  --database /path/to/activities.rebuilt.db \
  --supplement-database /path/to/existing/activities.db
```

The export importer creates one activity per Garmin summary and links matching FIT files by exact
UTC start time. Summary JSON and FIT payloads are retained as source evidence. The optional
supplement database preserves existing FIT payloads that are absent from the Connect export when an
exact summary match exists.

## USB wellness collection

**Sync watch** also reads `GARMIN/Monitor` and `GARMIN/Metrics`. It imports timestamped all-day
heart rate (bpm), walking/running step counters (steps), both resting-HR fields (bpm), and dated
`max_met_data.vo2_max` (mL/kg/min). Other messages are retained as original bytes, without interpretation.

Every observed file version is stored locally in SQLite `WatchFitArchives`, with its relative path,
SHA-256 and archive time. This includes malformed files. Back up the database to retain these originals.
Files are hashed on every wellness sync, including when size and modification time are unchanged.
Measurements reference an archive and are keyed by device serial, kind, channel, UTC time and day;
changed values update that observation while the earlier original remains archived. A file's parser
version advances only after its measurements commit. Failed files are retried on the next sync.
Activities retain their existing import behavior. `/api/sync` adds a `wellness` result containing
file/archive counts, per-kind added/updated/unchanged counts, and file errors.

Monitoring's own full timestamps anchor `timestamp_16`, including rollover. Timestamps in unrelated
messages must not advance this clock: the watch interleaves them with older monitoring windows.
Local day boundaries use `monitoring_info.local_timestamp - timestamp`. Metrics files lack a local
offset, so VO₂ Max dates use their UTC update time. Walking and running have independent cumulative
counters; use the SDK's `steps` subfield (twice the displayed cycles). For each channel, the first
counter contributes its value, increases contribute their delta, and a decrease starts a new segment.
A midnight closing counter with `duration_min=1440` belongs to the preceding day. Midnight resting-HR
summaries also close the preceding day. Days without a closing counter remain partial; totals cannot
recover a reset that happened entirely between collected observations. Multiple devices are never summed.

The canonical daily API prefers existing Connect values per measurement and fills missing values
from USB. It never adds USB steps to an exported day's total. VO₂ Max trends use Connect for a
matching day/sport and otherwise show the latest USB measurement for that day/sport. USB observations
remain separately available as source evidence, so importing an export before or after USB gives the
same preference. Data & Imports counts and the existing VO₂ Max view include USB history.

API routes (end bounds are exclusive):

- `/api/wellness/daily?start=2026-11-10&end=2026-11-13`: merged steps and both resting-HR values,
  source labels, partial-day flags, reset counts and observation cutoff.
- `/api/wellness/heart-rate?start=2026-11-10T00:00:00Z&end=2026-11-11T00:00:00Z`:
  readings with device and archive IDs; maximum range 31 days.
- `/api/wellness/watch-measurements?start=2026-11-10&end=2026-11-13`: source observations for
  all four measurements, including counters and archive IDs; maximum range 31 days.
- `/api/wellness/watch-files/{archiveId}`: exact original FIT bytes for reprocessing.

To import a saved collection without activities:

```sh
dotnet run --project tools/Garmin.Import -- import-watch-wellness /path/to/GARMIN --database /path/to/activities.db
```

For recovery, download archived originals into a separate directory's `Monitor` or `Metrics`
subfolder and use that command with a scratch database. Parser version increments trigger automatic
reprocessing of files present on subsequent syncs. Automatic ZIP-history recovery is outside this slice.

### Watch-file verification, 12 November 2026

The mounted watch exposed three monitoring files spanning 10–12 November (the first begins partway
through 10 November, with cumulative counters already populated), and seven metrics files spanning
10–12 November. All ten passed FIT integrity validation. A scratch-database import produced 2,523
heart-rate readings, 264 counter observations, four resting-HR pairs, and one VO₂ Max reading:
49 mL/kg/min at 2026-11-12 06:48:48 UTC. Daily steps were 17,989, 13,048 and 10,232 respectively;
12 November was partial through 13:02 UTC. Both resting-HR values were 45/46, 45/44 and 45/47.
A repeated import archived no additional versions and skipped all ten files. No real counter resets
were observed; synthetic checks exercise resets, midnight closure, compressed timestamp rollover,
interleaved timestamps, changed bytes with unchanged metadata, export precedence and corrupt files.

FIT timestamp conventions: [Garmin FIT decoding documentation](https://developer.garmin.com/fit/articles/cookbook/decoding_activity_files.html).

## Daily health views

Open **Daily health** in the sidebar for 30 days of daily steps and both resting-HR values. The page
starts on the latest collected heart-rate day, supports a date picker and previous/next day controls,
and labels partial USB totals and the source of each daily metric. Missing steps are distinct from zero.
Select a day in the history table to inspect it. Connect history remains preferred per field.

The all-day heart-rate chart uses watch-local wall time, rather than the browser's timezone. It leaves
gaps of two minutes or more open and breaks at device changes and backwards clock changes. Isolated
readings remain visible as points. Expand **View individual readings** for times, bpm and device IDs.
The watch collection cards show observation counts, date coverage and latest reading times in UTC.
An open Daily health page refreshes when watch sync finishes. **Refresh data** also reloads it on
demand. VO₂ Max stays in Trends.

Additional read-only API routes:

- `/api/wellness/collection`: per-kind watch observation counts, first/last local dates, latest UTC
  reading and the time the last new original file was archived (not the time of the last unchanged sync).
- `/api/wellness/heart-rate/day?date=2026-11-12`: readings for a watch-local calendar day, with explicit
  UTC timestamps plus the original local wall time. This avoids clipping a day at the server's midnight.

No new tables or reimport are needed for these views.

## Activity step totals from FIT

Walking and running activity imports read the first session's `total_strides` and convert full
strides to steps (two steps per stride). This matches the session used for activity distance.
Cycling cycles are excluded; absent or overflowing values remain missing. Existing Connect
summary values take precedence when FIT evidence is linked.

To fill missing activity steps from FIT bytes already stored in the database, back up the database
and preview the repair:

```sh
dotnet run --project tools/Garmin.Import -- backfill-activity-steps --database /path/to/activities.db
```

Add `--apply` to write the repair. The command never replaces existing step totals or imports
new activities. It checks stored hashes and FIT integrity, skips conflicting evidence, and reports
errors per activity. USB sync runs the same repair using stored FIT bytes, including when all
watch activity files are already indexed. The command can also run without a watch connection.

## Estimated distance on foot

Daily health and Trends → Movement share a daily movement calculation. The default walking step
length is 0.75 metres per step, editable between 0.2 and 1.5 metres and saved in this browser.
Changing it recalculates estimates without changing imported data. Automatic calibration is not
implemented yet.

For days with reconcilable walking/running activities, the estimate is recorded activity distance
plus `(daily steps - activity steps) × walking step length`. Hidden activities still count because
their steps remain in daily totals. Cycling and other sports do not contribute recorded distance.
If steps/distance/duration are missing, activities overlap, cross midnight, exceed daily steps,
or a day with activities is partial, the day uses a labelled step-only estimate. Undated foot
activities also prevent safe reconciliation. Missing daily steps yield no total distance estimate;
zero steps remain zero. Partial estimates are included in totals with explicit coverage counts.

Local activity start dates take precedence. UTC-only starts use the app's configured time zone
(`TZ` in Docker). Midnight crossings fall back on both affected days; an activity ending exactly
at midnight belongs to the preceding day. No midnight splitting is inferred from sparse samples.

`GET /api/wellness/daily?start=YYYY-MM-DD&end=YYYY-MM-DD&stepLength=0.75` includes a nested
`movement` result. `GET /api/trends/movement?period=6m&bucket=month&stepLength=0.75` returns daily
results and weekly/monthly buckets with complete, partial, missing and step-only day counts.
Supported periods are `6m`, `1y`, and `all`; ends are exclusive. Missing buckets remain null.
