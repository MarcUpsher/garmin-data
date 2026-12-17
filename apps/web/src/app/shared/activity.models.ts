export interface ActivityRow {
  id: number;
  startedAt: string | null;
  activityType: string | null;
  title: string | null;
  distanceMeters: number | null;
  elapsedTimeSeconds: number | null;
  movingTimeSeconds: number | null;
  averageHeartRateBpm: number | null;
  maximumHeartRateBpm: number | null;
  averagePaceSecondsPerKilometer: number | null;
  calories: number | null;
  lapCount: number;
  source: string;
  hasRecordSamples: boolean;
}

export interface ActivityLap {
  lapNumber: number;
  startedAtUtc: string | null;
  elapsedTimeSeconds: number | null;
  timerTimeSeconds: number | null;
  distanceMeters: number | null;
  averageHeartRateBpm: number | null;
  maximumHeartRateBpm: number | null;
  averageSpeedMetersPerSecond: number | null;
  maximumSpeedMetersPerSecond: number | null;
}

export interface ActivitySample {
  recordNumber: number;
  timestampUtc: string | null;
  distanceMeters: number | null;
  speedMetersPerSecond: number | null;
  heartRateBpm: number | null;
  altitudeMeters: number | null;
}

export interface ActivitySegmentSummary {
  startElapsedSeconds: number | null;
  endElapsedSeconds: number | null;
  startDistanceMeters: number | null;
  endDistanceMeters: number | null;
  distanceMeters: number | null;
  elevationGainMeters: number | null;
  elevationLossMeters: number | null;
  netElevationChangeMeters: number | null;
  averagePaceSecondsPerKilometer: number | null;
  startHeartRateBpm: number | null;
  endHeartRateBpm: number | null;
  peakHeartRateBpm: number | null;
  averageHeartRateBpm: number | null;
  durationSeconds: number | null;
}

export interface ActivityDetails extends ActivityRow {
  averagePaceSecondsPerKilometer: number | null;
  bestPaceSecondsPerKilometer: number | null;
  averageSpeedMetersPerSecond: number | null;
  maximumSpeedMetersPerSecond: number | null;
  totalAscentMeters: number | null;
}

export interface ActivityDetailResponse {
  activity: ActivityDetails;
  laps: ActivityLap[];
  records: ActivitySample[];
}

export interface ActivityPage { items: ActivityRow[]; totalCount: number; page: number; pageSize: number; }
export interface RunningConsistencyBucket {
  startDate: string;
  endDate: string;
  label: string;
  distanceKm: number;
  runCount: number;
  totalTimerTimeSeconds: number;
}
export interface RunningConsistencyResponse {
  period: '6m' | '1y' | 'all';
  bucket: 'month' | 'week';
  rangeStart: string;
  rangeEnd: string;
  buckets: RunningConsistencyBucket[];
}
export interface RunningPerformancePoint {
  activityId: number;
  startedAt: string;
  title: string | null;
  distanceMeters: number;
  effortKind: 'RollingSegment' | 'RecordedActivity';
  durationSeconds: number;
  startElapsedSeconds: number;
  endElapsedSeconds: number;
  observationCount: number;
  algorithmVersion: number;
  isPersonalBest: boolean;
}
export interface RunningPerformanceResponse {
  period: '6m' | '1y' | 'all';
  distanceMeters: number;
  rangeStart: string;
  rangeEnd: string;
  points: RunningPerformancePoint[];
  personalBestCount: number;
}
export interface PerformanceRebuildResult { activitiesProcessed: number; effortsUpdated: number; algorithmVersion: number; }
export interface SleepTrendPoint { month: string; averageSleepHours: number | null; nightCount: number; averageDeepSeconds: number | null; averageLightSeconds: number | null; averageRemSeconds: number | null; averageRespiration: number | null; excludedNightCount: number; }
export interface SleepTrendResponse { points: SleepTrendPoint[]; recordCount: number; rangeStart: string; rangeEnd: string; }
export interface Vo2TrendPoint { id: number; date: string; value: number | null; sport: string | null; subSport: string | null; deviceId: string | null; maxMet: number | null; isCalibrated: boolean | null; }
export interface Vo2TrendResponse { points: Vo2TrendPoint[]; recordCount: number; rangeStart: string; rangeEnd: string; }
export interface WellnessImportResult { sleepAdded: number; dailyWellnessAdded: number; vo2MaxAdded: number; dailyWellnessUpdated: number; skipped: number; invalid: number; firstDate: string | null; lastDate: string | null; }
export interface WellnessImportStatus {
  connectStepsConfigured: boolean;
  sleepRecords: number; sleepFirstDate: string | null; sleepLastDate: string | null;
  dailyWellnessRecords: number; dailyWellnessNeedsUpdate: number; wellnessFirstDate: string | null; wellnessLastDate: string | null;
  vo2MaxRecords: number; vo2FirstDate: string | null; vo2LastDate: string | null;
}
export interface WatchWellnessSyncResult { filesScanned: number; archived: number; skipped: number; failed: number; measurements: Record<string, { imported: number; updated: number; skipped: number }>; errors: string[]; }
export interface SyncResult {
  wellness?: WatchWellnessSyncResult | null;
  bluetooth?: { error: string | null } | null;
  connectSteps?: { added: number; updated: number; error: string | null } | null;
  movement: { examined: number; updated: number; missing: number; errors: string[] };
  performance: PerformanceRebuildResult;
  imported: number;
  skipped: number;
  failed: number;
  recordCount: number;
  lapCount: number;
  filesScanned: number;
  filesHashed: number;
  errors: string[];
  mount: string | null;
}

export type RunningEfficiencyDistance = 'all' | '6k' | '8k';

export interface RunningEfficiencyWindow {
  start: string;
  end: string;
  count: number;
  median: number | null;
}

export interface RunningEfficiencyRun {
  activityId: number;
  date: string;
  score: number;
  isRetrospective: boolean;
  fullDistanceMeters: number;
  routeDifficulty: number;
  observedHeartRateBpm: number;
  restingHeartRateBpm: number;
  fullPaceSecondsPerKm: number;
  adjustedPaceSecondsPerKm: number;
  expectedPaceSecondsPerKm: number;
  qualityWarning?: string | null;
  manuallyExcluded?: boolean;
}

export interface RunningEfficiencyPoint {
  date: string;
  trailing: RunningEfficiencyWindow;
  breakBefore: boolean;
  runs: RunningEfficiencyRun[];
}

export interface RunningEfficiencyResponse {
  status: string;
  rangeStart: string;
  rangeEnd: string;
  distance: RunningEfficiencyDistance;
  modelVersion: string;
  terrainVersion: string | null;
  computedAtUtc: string | null;
  reference: {
    start: string;
    end: string;
    runCount: number;
    minimumHeartRateAboveRest: number;
    maximumHeartRateAboveRest: number;
  } | null;
  current: RunningEfficiencyWindow;
  previous: RunningEfficiencyWindow;
  change: number | null;
  latestSupportedRun: RunningEfficiencyRun | null;
  points: RunningEfficiencyPoint[];
  exclusionCounts: Record<string, number>;
}
