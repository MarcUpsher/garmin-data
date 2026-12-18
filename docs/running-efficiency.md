# Running efficiency calculations

The data library measures terrain-adjusted speed relative to a personal reference at the same heart rate above rest. A score of 105 means 5% faster than expected. Route difficulty uses a separate scale where flat ground is 100. Both estimates can vary with recording quality, surface, weather and pacing.

## Calling the library

1. Use `RunningEfficiencyPreparation.Prepare` with a visible activity, its records and daily resting heart rates. Use `RestingHeartRates` with imported daily summaries only. Adding watch fallback measurements changes reference support and requires separate validation. Supply the preceding 28 calendar days even across the requested report boundary. Preparation excludes the first five minutes from both speed and heart rate. Preserve the failure reason for runs without adequate data.
2. Open the [offline terrain grid](running-terrain.md) once and dispose it after the batch. Call `RunningTerrainEngine.Analyze` separately for the full track and the track after warm-up. Pass the factors in that order to `RunningEfficiencyCalculator.Adjust`. Missing terrain must remain missing. Substituting 1 would label unknown terrain as flat.
3. Call `FitReference` on an explicit fixed period of at least 20 distinct qualifying activities with varied effort. It fits log speed against heart rate above rest with robust weights. Reuse that reference across all display periods and distances. `Score` excludes runs outside the reference effort range from the primary trend. Changing the reference changes the meaning of 100.
4. Supply `RunningEfficiencyTrend.Build` with scores including at least 55 days before the requested period for adjacent four-week comparisons. A window needs three supported runs. An empty window has no score. Distance bands use the full recorded distance.

These components have no persistence or network requirements beyond reading prepared local terrain files. The caller owns reference storage and cache invalidation. Keep private traces and fitted personal coefficients out of source control.

Run the synthetic checks with `dotnet run --project tests/Garmin.Data.Checks`. No personal database or survey downloads are required.

## Trends API

Enable [local terrain](running-terrain.md) and set `GARMIN_EFFICIENCY_START` and `GARMIN_EFFICIENCY_END` to the inclusive reference dates in YYYY-MM-DD format. They initialise a missing reference only. A later sync does not automatically move the baseline. Without usable dates the API reports `ReferenceRequired` for an uncalibrated profile.

`GET /api/trends/running-efficiency?period=1y&distance=all` accepts `6m` (default), `1y`, or `all`, and `all` (default), `6k`, or `8k`. Unknown values return HTTP 400. Dates use an exclusive range end. Current and previous summaries cover adjacent 28-day windows through today. Each point groups one day's runs, with the rolling median, count and a line-break flag. Pace fields are seconds per kilometre. Exclusion counts are scoped to the display range and distance band. No coordinates are returned.

Check status before plotting. `Building` means retry shortly. `TerrainUnavailable` means the terrain bundle is absent. `InsufficientReference` means the selected period does not support a fit. `ReferenceStale` retains the previous model and should display a warning. `Unavailable` means the background job failed and will retry. The worker checks SQLite commits and terrain manifest changes every five seconds. Allow a polling interval plus processing time after imports and visibility changes. Replace the manifest last when publishing a changed terrain bundle. Use a new dataset version for any change in tile content.

## Cache and reference lifecycle

The worker owns a directory beside the database named after the database file with `.efficiency` appended. Treat its contents as personal data. Back up `reference.json` together with the database. The derived `cache.json` can be recreated. An initial fit with too few runs is retried on input changes or restart when dates are configured.

To deliberately change a fitted reference, stop the service, archive the reference and cache files while keeping exclusions.json in place, set the new dates and start the service. Check status and reference dates before comparing scores. To roll back, stop the service and restore the archived directory and original dates. Do not compare scores across different calibrations.

## Review and exclusion

A quality warning is a prompt to check the recording. It does not change the score. A runner can exclude a supported run for any reason and restore it later. Excluded scores stay selectable but do not contribute to rolling windows, latest supported run, or new reference fits. A previously fitted reference stays fixed and is marked stale if a member is excluded.

Send `PUT /api/trends/running-efficiency/{activityId}/exclusion` with JSON `{"excluded":true}` to exclude or `{"excluded":false}` to restore. After HTTP 204 reload the trend and retry while it is building. Exclusions live in `exclusions.json` beside the reference. Back it up with the database and retain it when recalibrating. Activity records, visibility, distance totals and other trends are unchanged.

## Trend status

The API returns `trendStatus` with a label and explanation for the selected distance. The assessment compares the two latest non-overlapping 28-day periods. It skips flagged runs as well as manual exclusions. The chart, goal and score summaries retain flagged runs unless manually excluded, so their medians can differ from the assessment.

Each period needs qualifying runs on four distinct dates, including at least one run in the past 14 days for the latest period. Otherwise the label is Insufficient evidence. For each run, take its absolute deviation from its own period's median. The threshold is the larger of 2.5 points and 1.4826 times the pooled median of those deviations. This robust estimate allows more variation when scores are scattered. The floor keeps small changes from triggering a direction when variation is low. A shift strictly above the threshold in magnitude gives Improving or Declining. Smaller shifts and ties give Maintaining. These are descriptive rules, not a statistical test or a prediction of future performance.
