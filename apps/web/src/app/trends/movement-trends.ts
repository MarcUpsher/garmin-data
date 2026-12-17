import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { Component, computed, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { MovementBucket, MovementResponse, MovementSettings, movementMethod } from '../shared/movement';
import { WatchSyncService } from '../shared/watch-sync.service';

@Component({
  selector: 'app-movement-trends', imports: [DatePipe, DecimalPipe],
  templateUrl: './movement-trends.html', styleUrl: './movement-trends.scss'
})
export class MovementTrends {
  readonly period = input<'6m' | '1y' | 'all'>('6m');
  protected readonly settings = inject(MovementSettings);
  private readonly http = inject(HttpClient);
  private readonly reload = signal(0);
  protected readonly bucket = signal<'month' | 'week'>('month');
  protected readonly metric = signal<'km' | 'steps'>('km');
  protected readonly response = signal<MovementResponse | null>(null);
  protected readonly loading = signal(false);
  protected readonly error = signal(false);
  protected readonly inputError = signal(false);
  protected readonly selected = signal<MovementBucket | null>(null);
  protected readonly periods = computed(() => this.response()?.buckets.slice().reverse() ?? []);
  protected readonly method = movementMethod;
  protected readonly rows = computed(() => {
    const selected = this.selected();
    return this.response()?.days.filter(d => selected && d.calendarDate >= selected.startDate && d.calendarDate < selected.endDate) ?? [];
  });
  protected readonly maximum = computed(() => Math.max(1, ...this.response()?.buckets.map(b => this.value(b) ?? 0) ?? []));
  protected readonly coverage = computed(() => (this.response()?.buckets ?? []).reduce((sum, b) => ({
    complete: sum.complete + b.completeDays, partial: sum.partial + b.partialDays, missing: sum.missing + b.missingDays
  }), { complete: 0, partial: 0, missing: 0 }));
  protected readonly total = computed(() => {
    const days = this.response()?.days.filter(d => d.estimatedKm !== null) ?? [];
    return days.length ? days.reduce((sum, d) => sum + d.estimatedKm!, 0) : null;
  });
  constructor() {
    inject(WatchSyncService).finished$.pipe(takeUntilDestroyed()).subscribe(() => this.retry());
    effect(onCleanup => {
      this.reload();
      const params = { period: this.period(), bucket: this.bucket(), stepLength: this.settings.stepLength() };
      this.loading.set(true); this.error.set(false); this.response.set(null); this.selected.set(null);
      const request = this.http.get<MovementResponse>('/api/trends/movement', { params }).subscribe({
        next: value => { this.response.set(value); this.selected.set(value.buckets.filter(b => b.estimatedKm !== null).at(-1) ?? null); this.loading.set(false); },
        error: () => { this.error.set(true); this.loading.set(false); }
      });
      onCleanup(() => request.unsubscribe());
    });
  }
  protected value(bucket: MovementBucket): number | null { return this.metric() === 'km' ? bucket.estimatedKm : bucket.totalSteps; }
  protected changeLength(value: string): void { this.inputError.set(!this.settings.set(value)); }
  protected retry(): void { this.reload.update(n => n + 1); }
}
