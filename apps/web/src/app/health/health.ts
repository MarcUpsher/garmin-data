import { MovementSettings, movementMethod } from '../shared/movement';
import { DatePipe, DecimalPipe } from '@angular/common';
import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { HttpClient, HttpParams } from '@angular/common/http';
import { RouterLink } from '@angular/router';
import { Subscription } from 'rxjs';
import { CollectionStatus, DailyHealth, HeartRateReading, heartRateChart, shiftDate, validDate } from './health.models';
import { WatchSyncService } from '../shared/watch-sync.service';

@Component({
  selector: 'app-health', imports: [DatePipe, DecimalPipe, RouterLink],
  templateUrl: './health.html', styleUrl: './health.scss'
})
export class Health implements OnInit, OnDestroy {
  protected readonly movementSettings = inject(MovementSettings);
  protected readonly lengthError = signal(false);
  protected readonly movementMethod = movementMethod;
  protected changeLength(value: string): void {
    this.lengthError.set(!this.movementSettings.set(value));
    if (!this.lengthError()) this.loadDay();
  }
  private readonly http = inject(HttpClient);
  private collectionRequest?: Subscription;
  private dailyRequest?: Subscription;
  private heartRequest?: Subscription;
  private followLatest = true;
  protected readonly date = signal(new Date().toLocaleDateString('en-CA'));
  protected readonly collection = signal<CollectionStatus | null>(null);
  protected readonly collectionLoading = signal(true);
  protected readonly collectionError = signal(false);
  protected readonly daily = signal<DailyHealth[]>([]);
  protected readonly dailyLoading = signal(false);
  protected readonly dailyError = signal(false);
  protected readonly heart = signal<HeartRateReading[]>([]);
  protected readonly heartLoading = signal(false);
  protected readonly heartError = signal(false);
  protected readonly chart = computed(() => heartRateChart(this.heart()));
  protected readonly selected = computed(() => this.daily().find(r => r.calendarDate === this.date()));
  protected readonly maxSteps = computed(() => Math.max(1, ...this.daily().map(r => r.totalSteps ?? 0)));
  protected readonly days = computed(() => Array.from({ length: 30 }, (_, i) => {
    const date = shiftDate(this.date(), -i);
    return { date, record: this.daily().find(r => r.calendarDate === date) };
  }));
  protected readonly kinds = [
    { kind: 'heart-rate', label: 'All-day heart rate' }, { kind: 'steps-counter', label: 'Step counters' },
    { kind: 'resting-heart-rate', label: 'Resting heart rate' }, { kind: 'vo2-max', label: 'VO₂ Max' }
  ];
  protected readonly hours = [0, 6, 12, 18, 24];

  constructor() {
    inject(WatchSyncService).finished$.pipe(takeUntilDestroyed()).subscribe(() => this.refresh());
  }

  ngOnInit(): void { this.refresh(); }
  ngOnDestroy(): void { this.collectionRequest?.unsubscribe(); this.dailyRequest?.unsubscribe(); this.heartRequest?.unsubscribe(); }

  protected refresh(): void {
    this.collectionRequest?.unsubscribe(); this.collectionLoading.set(true); this.collectionError.set(false);
    this.collectionRequest = this.http.get<CollectionStatus>('/api/wellness/collection').subscribe({
      next: value => {
        this.collection.set(value); this.collectionLoading.set(false);
        if (this.followLatest) {
          const latest = value.measurements.find(m => m.kind === 'heart-rate')?.lastDate
            ?? value.measurements.map(m => m.lastDate).sort().at(-1);
          const latestDate = [latest, value.latestConnectStepDate]
            .filter((date): date is string => typeof date === 'string' && validDate(date)).sort().at(-1);
          if (latestDate) this.date.set(latestDate);
        }
        this.loadDay();
      },
      error: () => { this.collectionLoading.set(false); this.collectionError.set(true); this.loadDay(); }
    });
  }
  protected changeDate(value: string): void {
    if (!validDate(value)) return;
    this.followLatest = false;
    this.date.set(value); this.loadDay();
  }
  protected moveDay(delta: number): void { this.changeDate(shiftDate(this.date(), delta)); }
  protected status(kind: string) { return this.collection()?.measurements.find(m => m.kind === kind); }
  protected source(value: string | null | undefined): string {
    if (value === 'GarminConnectApi') return 'Garmin Connect';
    return value === 'WatchFIT' ? 'Watch FIT' : value === 'GarminConnectExport' ? 'Connect export' : 'No source';
  }
  protected loadDay(): void {
    this.dailyRequest?.unsubscribe(); this.heartRequest?.unsubscribe();
    this.daily.set([]); this.heart.set([]);
    this.dailyLoading.set(true); this.heartLoading.set(true); this.dailyError.set(false); this.heartError.set(false);
    const params = new HttpParams().set('start', shiftDate(this.date(), -29)).set('end', shiftDate(this.date(), 1)).set('stepLength', this.movementSettings.stepLength());
    this.dailyRequest = this.http.get<DailyHealth[]>('/api/wellness/daily', { params }).subscribe({
      next: rows => { this.daily.set(rows); this.dailyLoading.set(false); },
      error: () => { this.dailyError.set(true); this.dailyLoading.set(false); }
    });
    this.heartRequest = this.http.get<HeartRateReading[]>('/api/wellness/heart-rate/day', { params: { date: this.date() } }).subscribe({
      next: rows => { this.heart.set(rows); this.heartLoading.set(false); },
      error: () => { this.heartError.set(true); this.heartLoading.set(false); }
    });
  }
}
