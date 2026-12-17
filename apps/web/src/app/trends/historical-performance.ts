import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { Component, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { catchError, merge, of, retry, startWith, Subject, switchMap, tap } from 'rxjs';
import { ActivityDetail } from '../activities/activity-detail';
import { WatchSyncService } from '../shared/watch-sync.service';

export interface HistoryRun {
  activityId: number;
  date: string;
  distanceMeters: number;
  heartRateBpm: number;
  rawSpeedMetersPerSecond: number;
  terrainFactor: number | null;
  rawSpeedAt165: number | null;
  terrainSpeedAt165: number | null;
  qualityWarning: string | null;
  sessionExcluded: boolean;
  repairedTimestamp: boolean;
}
export interface HistoryYear {
  year: number;
  runCount: number;
  distanceMeters: number;
  usableRunCount: number;
  cleanRunCount: number;
  terrainRunCount: number;
}
export interface HistorySnapshot {
  years: HistoryYear[];
  runs: HistoryRun[];
  exclusionCounts: Record<string, number>;
}

type Metric = 'pace' | 'heart' | 'model' | 'any';
type Distance = 'six' | 'all' | 'eight';

function median(values: number[]) {
  values.sort((a, b) => a - b);
  const n = values.length;
  return n ? (values[Math.floor((n - 1) / 2)] + values[Math.floor(n / 2)]) / 2 : null;
}

export function compareRuns(data: HistorySnapshot, metric: Metric, distance: Distance,
  adjusted: boolean, recent: boolean, asOf: string) {
  const end = Number(asOf.slice(0, 4));
  const from = end + '-' + String(Math.max(1, Number(asOf.slice(5, 7)) - 1)).padStart(2, '0') + '-01';
  const first = Math.min(end, ...data.years.map(y => y.year));
  const grouped = new Map<number, HistoryRun[]>();
  for (const run of data.runs) {
    if (run.qualityWarning || run.sessionExcluded || run.date > asOf) continue;
    const year = Number(run.date.slice(0, 4));
    if (year === end && recent && run.date < from) continue;
    if (distance !== 'all' && Math.abs(run.distanceMeters - (distance === 'six' ? 6000 : 8000)) > 500) continue;
    if (!grouped.has(year)) grouped.set(year, []);
    grouped.get(year)!.push(run);
  }
  const groups = Array.from({ length: end - first + 1 }, (_, index) => {
    const year = first + index;
    const volume = data.years.find(item => item.year === year);
    const eligible = grouped.get(year) ?? [];
    const runs = eligible.flatMap(run => {
      const raw = 1000 / run.rawSpeedMetersPerSecond;
      const flat = run.terrainFactor ? raw / run.terrainFactor : null;
      const modelSpeed = adjusted ? run.terrainSpeedAt165 : run.rawSpeedAt165;
      const pace = metric === 'model' ? (modelSpeed ? 1000 / modelSpeed : null) : adjusted ? flat : raw;
      if (pace == null || !Number.isFinite(pace)) return [];
      if (metric === 'pace' && (run.heartRateBpm < 160 || run.heartRateBpm > 170)) return [];
      if (metric === 'heart' && (pace < 290 || pace > 305)) return [];
      return [{ ...run, raw, flat, pace, value: metric === 'heart' ? run.heartRateBpm : pace }];
    }).sort((a,b) => b.date.localeCompare(a.date));
    return { year, volume, runs, eligible: eligible.length,
      coverage: eligible.filter(r => r.terrainFactor != null).length,
      bpm: median(runs.map(r => r.heartRateBpm)),
      value: runs.length >= 5 ? median(runs.map(r => r.value)) : null };
  });
  const values = groups.flatMap(g => g.runs.map(r => r.value));
  const min = Math.floor(Math.min(...values, metric === 'heart' ? 160 : 300) / 10) * 10;
  const max = Math.ceil(Math.max(...values, min + 20) / 10) * 10;
  const maximumDistance = Math.max(1, ...groups.map(g => g.volume?.distanceMeters ?? 0));
  return { groups, min, max, maximumDistance, from, end, latest: groups.at(-1)! };
}

@Component({
  selector: 'app-historical-performance',
  templateUrl: './historical-performance.html',
  styleUrl: './historical-performance.scss',
  imports: [DatePipe, DecimalPipe, ActivityDetail],
})
export class HistoricalPerformance {
  private readonly http = inject(HttpClient);
  protected readonly reload = new Subject<void>();
  protected readonly data = signal<HistorySnapshot | null>(null);
  protected readonly error = signal(false);
  protected readonly metric = signal<Metric>('pace');
  protected readonly distance = signal<Distance>('six');
  protected readonly adjusted = signal(true);
  protected readonly recent = signal(true);
  protected readonly selected = signal<number | null>(null);
  protected readonly detail = signal<number | null>(null);
  protected readonly today = new Date().toLocaleDateString('sv-SE');
  protected readonly comparison = computed(() => {
    const data = this.data();
    if (!data?.years.length) return null;
    const view = compareRuns(data, this.metric(), this.distance(), this.adjusted(), this.recent(), this.today);
    const past = view.groups.slice(0, -1);
    const reference = past.find(g => g.year === this.selected()) ??
      past.sort((a,b) => (b.volume?.cleanRunCount ?? 0) - (a.volume?.cleanRunCount ?? 0))[0];
    const delta = reference?.value != null && view.latest.value != null
      ? reference.value - view.latest.value : null;
    return { ...view, reference, delta, ticks: [view.min, (view.min + view.max) / 2, view.max] };
  });
  protected readonly allRuns = computed(() => this.data()?.years.reduce((sum,y) => sum + y.runCount, 0) ?? 0);
  protected readonly clean = computed(() => this.data()?.runs.filter(r => !r.sessionExcluded && !r.qualityWarning).length ?? 0);
  protected readonly abs = Math.abs;

  constructor() {
    merge(this.reload, inject(WatchSyncService).finished$).pipe(
      startWith(null),
      tap(() => { this.error.set(false); this.data.set(null); }),
      switchMap(() => this.http.get<HistorySnapshot>('/api/trends/historical-performance').pipe(
        retry({ count: 1, delay: 500 }),
        catchError(() => { this.error.set(true); return of(null); }),
      )),
      takeUntilDestroyed(),
    ).subscribe(data => {
      if (data && !data.runs.some(r => r.terrainFactor != null)) this.adjusted.set(false);
      this.data.set(data);
    });
  }

  protected pace(seconds: number | null): string {
    if (seconds == null) return '—';
    const n = Math.round(seconds);
    return Math.floor(n / 60) + ':' + String(n % 60).padStart(2, '0');
  }

  protected format(value: number | null): string {
    if (value == null) return '—';
    return this.metric() === 'heart' ? value.toFixed(1) : this.pace(value);
  }
}
