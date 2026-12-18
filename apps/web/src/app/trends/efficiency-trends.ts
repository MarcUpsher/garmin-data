import { DatePipe, DecimalPipe } from '@angular/common';
import { Component, DestroyRef, ElementRef, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { EMPTY, expand, finalize, merge, of, switchMap, timer } from 'rxjs';
import { ActivityDetail } from '../activities/activity-detail';
import { RunningEfficiencyDistance, RunningEfficiencyResponse, RunningEfficiencyRun } from '../shared/activity.models';
import { ActivityService } from '../shared/activity.service';
import { WatchSyncService } from '../shared/watch-sync.service';
import { EfficiencyChart } from './efficiency-chart';

const goalKey = 'garmin.running-efficiency-goal';
const defaultGoal = 112;

function readGoal(): number | null {
  try {
    const saved = localStorage.getItem(goalKey);
    if (saved === 'off') return null;
    const value = Number(saved);
    if (value > 0 && value < 1000) return value;
  } catch { /* The chart still works when storage is disabled. */ }
  return defaultGoal;
}

const exclusionLabels: Record<string, string> = {
  MissingStart: 'No recorded start time',
  DistanceOutsideRange: 'Distance outside 4.75–10.5 km',
  DurationOutsideRange: 'Timer time outside 20–65 minutes',
  PausedOrMissingElapsedTime: 'Paused for over 2% of timer time or missing elapsed time',
  IncompatibleSession: 'Intervals, treadmill or another excluded session type',
  InsufficientGps: 'Too few GPS samples',
  InsufficientHeartRate: 'Too few heart-rate samples',
  InvalidTrace: 'Conflicting or invalid activity samples',
  InsufficientTrimmedDuration: 'Too little recorded time after the first five minutes',
  IncompleteGpsTrace: 'GPS track ends too far from the recorded finish',
  InsufficientHeartRateCoverage: 'Gaps in heart-rate coverage after the first five minutes',
  InsufficientRestingHeartRate: 'Fewer than seven resting-heart-rate days in the preceding 28 days',
  TerrainUnavailable: 'Route terrain could not be calculated',
  EffortOutsideReference: 'Heart rate above rest outside the reference range',
  ManuallyExcluded: 'Manually excluded from the efficiency trend',
};

@Component({
  selector: 'app-efficiency-trends',
  imports: [ActivityDetail, DatePipe, DecimalPipe, EfficiencyChart],
  templateUrl: './efficiency-trends.html',
  styleUrl: './efficiency-trends.scss',
})
export class EfficiencyTrends {
  protected readonly goal = signal(readGoal());
  protected readonly editingGoal = signal(false);
  protected readonly temporaryGoal = signal(false);
  protected readonly goalGap = computed(() => {
    const median = this.result()?.current.median;
    const goal = this.goal();
    return goal == null || median == null ? null : Math.round((goal - median) * 100) / 100;
  });

  protected saveGoal(value: number | null): void {
    if (value !== null && !(value > 0 && value < 1000)) return;
    this.goal.set(value);
    this.editingGoal.set(false);
    try {
      localStorage.setItem(goalKey, value == null ? 'off' : String(value));
      this.temporaryGoal.set(false);
    } catch { this.temporaryGoal.set(true); }
  }

  readonly period = input<'6m' | '1y' | 'all'>('6m');

  private readonly service = inject(ActivityService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly watchSync = inject(WatchSyncService);
  private readonly refresh = signal(0);
  private readonly runDetail = viewChild<ElementRef<HTMLElement>>('runDetail');
  private loadedQuery: string | null = null;

  protected readonly distanceOptions: { value: RunningEfficiencyDistance; label: string }[] = [
    { value: 'all', label: 'All distances' },
    { value: '6k', label: '5.5–6.5 km' },
    { value: '8k', label: '7.5–8.5 km' },
  ];
  protected readonly distance = signal<RunningEfficiencyDistance>('all');
  protected readonly result = signal<RunningEfficiencyResponse | null>(null);
  protected readonly loading = signal(true);
  protected readonly failed = signal(false);
  protected readonly selectedId = signal<number | null>(null);
  protected readonly savingExclusion = signal(false);
  protected readonly exclusionErrorId = signal<number | null>(null);
  protected readonly openActivityId = signal<number | null>(null);
  protected readonly rows = computed(() => this.result()?.points.slice().reverse()
    .flatMap(point => point.runs.slice().reverse().map(run => ({ run, trailing: point.trailing }))) ?? []);
  protected readonly selected = computed(() => this.rows().find(row => row.run.activityId === this.selectedId())?.run);
  protected readonly lastMedian = computed(() => this.result()?.points.slice().reverse()
    .find(point => point.trailing.median !== null && point.runs.some(run => !run.manuallyExcluded))?.trailing);
  protected readonly exclusions = computed(() => Object.entries(this.result()?.exclusionCounts ?? {})
    .filter(([, count]) => count > 0)
    .sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
    .map(([reason, count]) => ({ reason, count, label: exclusionLabels[reason] ?? reason })));
  protected readonly excludedCount = computed(() => this.exclusions().reduce((sum, row) => sum + row.count, 0));

  constructor() {
    // The worker checks for imported data every five seconds.
    this.watchSync.finished$.pipe(
      switchMap(() => merge(of(0), timer(6500))),
      takeUntilDestroyed(),
    ).subscribe(() => this.retry());

    effect(onCleanup => {
      const period = this.period();
      const distance = this.distance();
      const query = `${period}/${distance}`;
      this.refresh();
      this.loading.set(true);
      this.failed.set(false);
      if (query !== this.loadedQuery) {
        this.result.set(null);
      }

      const fetch = () => this.service.runningEfficiency(period, distance);
      let pending: RunningEfficiencyResponse | null = null;
      const request = fetch().pipe(expand((value, attempt) =>
        value.status === 'Building' && attempt < 8 ? timer(1500).pipe(switchMap(fetch)) : EMPTY,
      )).subscribe({
        next: value => {
          this.loadedQuery = query;
          const displayedStatus = untracked(this.result)?.status;
          if (value.status === 'Building' && (displayedStatus === 'Ready' || displayedStatus === 'ReferenceStale')) {
            pending = value;
            return;
          }

          pending = null;
          this.result.set(value);
          if (value.status === 'Ready' || value.status === 'ReferenceStale') {
            const runs = value.points.flatMap(point => point.runs);
            const selected = untracked(this.selectedId);
            if (!runs.some(run => run.activityId === selected)) {
              const latest = runs.find(run => run.activityId === value.latestSupportedRun?.activityId);
              this.selectedId.set(latest?.activityId ?? runs.at(-1)?.activityId ?? null);
            }
          }
          this.loading.set(false);
        },
        error: () => {
          this.failed.set(true);
          this.loading.set(false);
        },
        complete: () => {
          if (pending) this.result.set(pending);
          this.loading.set(false);
        },
      });

      onCleanup(() => request.unsubscribe());
    });
  }

  protected retry(): void {
    this.refresh.update(value => value + 1);
  }

  protected selectRun(id: number): void {
    this.selectedId.set(id);
    const detail = this.runDetail()?.nativeElement;
    if (detail?.ownerDocument.defaultView?.matchMedia?.('(max-width: 660px)').matches)
      detail.scrollIntoView({ block: 'start' });
  }

  protected toggleExclusion(run: RunningEfficiencyRun): void {
    if (this.savingExclusion() || this.loading()) return;
    this.savingExclusion.set(true);
    this.exclusionErrorId.set(null);
    this.service.setRunningEfficiencyExclusion(run.activityId, !run.manuallyExcluded).pipe(
      takeUntilDestroyed(this.destroyRef),
      finalize(() => this.savingExclusion.set(false)),
    ).subscribe({
      next: () => {
        this.loading.set(true);
        this.retry();
      },
      error: () => this.exclusionErrorId.set(run.activityId),
    });
  }

  protected pace(seconds: number | null): string {
    if (seconds === null || !Number.isFinite(seconds) || seconds <= 0) return '—';
    const rounded = Math.round(seconds);
    return `${Math.floor(rounded / 60)}:${String(rounded % 60).padStart(2, '0')} /km`;
  }
}
