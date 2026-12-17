import { MovementDay } from '../shared/movement';
export interface DailyHealth {
  movement?: MovementDay;
  calendarDate: string;
  totalSteps: number | null;
  restingHeartRateBpm: number | null;
  currentDayRestingHeartRateBpm: number | null;
  stepsSource: string | null;
  restingHeartRateSource: string | null;
  currentDayRestingHeartRateSource: string | null;
  stepsPartial: boolean;
  stepCounterResets: number;
  observedThroughUtc: string | null;
}
export interface HeartRateReading {
  id: number; timestampUtc: string; timestampLocal: string; heartRateBpm: number; deviceId: string; archiveId: number;
}
export interface CollectionStatus {
  measurements: { kind: string; count: number; firstDate: string; lastDate: string; latestReadingUtc: string }[];
  lastArchivedAtUtc: string | null;
  latestConnectStepDate?: string | null;
}

export function shiftDate(date: string, days: number): string {
  const value = new Date(date + 'T12:00:00Z');
  value.setUTCDate(value.getUTCDate() + days);
  return value.toISOString().slice(0, 10);
}
export function validDate(date: string): boolean {
  return /^\d{4}-\d{2}-\d{2}$/.test(date) && Number.isFinite(Date.parse(date + 'T00:00:00Z'))
    && new Date(date + 'T00:00:00Z').toISOString().slice(0, 10) === date && date >= '1990-01-01' && date <= '9998-12-31';
}

export function heartRateChart(readings: HeartRateReading[]) {
  const valid = readings.filter(r => r.heartRateBpm > 0 && Number.isFinite(r.heartRateBpm)
    && Number.isFinite(Date.parse(r.timestampUtc)) && /T\d{2}:\d{2}:\d{2}/.test(r.timestampLocal))
    .sort((a, b) => Date.parse(a.timestampUtc) - Date.parse(b.timestampUtc) || a.deviceId.localeCompare(b.deviceId));
  const low = valid.length ? Math.max(0, Math.floor((Math.min(...valid.map(r => r.heartRateBpm)) - 5) / 10) * 10) : 40;
  const high = valid.length ? Math.max(low + 20, Math.ceil((Math.max(...valid.map(r => r.heartRateBpm)) + 5) / 10) * 10) : 100;
  const points = valid.map(r => {
    const time = r.timestampLocal.slice(11, 19);
    const [h, m, s] = time.split(':').map(Number);
    return { ...r, time, x: 60 + (h * 3600 + m * 60 + s) / 86400 * 900,
      y: 230 - (r.heartRateBpm - low) / (high - low) * 205 };
  });
  const segments: string[] = [];
  let path = '';
  points.forEach((point, i) => {
    const previous = points[i - 1];
    if (!previous || point.deviceId !== previous.deviceId || point.x <= previous.x
      || Date.parse(point.timestampUtc) - Date.parse(previous.timestampUtc) >= 120000) {
      if (path) segments.push(path);
      path = `M${point.x},${point.y}`;
    } else path += ` L${point.x},${point.y}`;
  });
  if (path) segments.push(path);
  return { points, segments, ticks: Array.from({ length: 5 }, (_, i) => ({ y: 230 - i / 4 * 205, value: Math.round(low + (high - low) * i / 4) })) };
}
