import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Health } from './health';

const collection = { measurements: [{ kind: 'heart-rate', count: 2, firstDate: '2026-11-10', lastDate: '2026-11-12', latestReadingUtc: '2026-11-12T13:02:00Z' }], lastArchivedAtUtc: '2026-11-12T13:30:00Z' };
const day = { movement: { calendarDate: '2026-11-12', totalSteps: 0, partial: true, estimatedKm: 0, recordedKm: 0, estimatedWalkingKm: 0, method: 'walking-estimate', reason: null }, calendarDate: '2026-11-12', totalSteps: 0, restingHeartRateBpm: 45, currentDayRestingHeartRateBpm: 47,
  stepsSource: 'WatchFIT', restingHeartRateSource: 'GarminConnectExport', currentDayRestingHeartRateSource: 'WatchFIT',
  stepsPartial: true, stepCounterResets: 0, observedThroughUtc: '2026-11-12T13:02:00Z' };

describe('Daily health', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({ imports: [Health], providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()] }).compileComponents();
  });
  it('opens the latest collected day and distinguishes zero steps, partial days and missing data', () => {
    const fixture = TestBed.createComponent(Health); fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/wellness/collection').flush(collection);
    const daily = http.expectOne(r => r.url === '/api/wellness/daily');
    expect(daily.request.params.get('start')).toBe('2026-10-14');
    expect(daily.request.params.get('end')).toBe('2026-11-13'); daily.flush([day]);
    const heart = http.expectOne(r => r.url === '/api/wellness/heart-rate/day');
    expect(heart.request.params.get('date')).toBe('2026-11-12'); heart.flush([]);
    fixture.detectChanges();
    const page = fixture.nativeElement as HTMLElement;
    expect(page.querySelector<HTMLInputElement>('input[type=date]')!.value).toBe('2026-11-12');
    expect(page.querySelector('.summary-grid article strong')!.textContent!.trim()).toBe('0');
    expect(page.textContent).toContain('Partial day');
    expect(page.querySelectorAll('.summary-grid article')[3].textContent).toContain('0.0');
    expect(page.querySelectorAll('.summary-grid article')[3].textContent).toContain('Walking estimate');
    expect(page.querySelectorAll('.history-table tbody tr')).toHaveLength(30);
    expect(page.querySelectorAll('.summary-grid article')[1].textContent).toContain('Connect export');
    expect(page.querySelectorAll('.summary-grid article')[2].textContent).toContain('Watch FIT');
    expect(page.textContent).toContain('No all-day heart-rate readings for this day');
    expect(page.textContent).toContain('No data'); http.verify();
  });
  it('cancels previous day requests and clears the old chart when moving to another day', () => {
    const fixture = TestBed.createComponent(Health); fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/wellness/collection').flush(collection);
    const staleDaily = http.expectOne(r => r.url === '/api/wellness/daily');
    const staleHeart = http.expectOne(r => r.url === '/api/wellness/heart-rate/day');
    fixture.nativeElement.querySelector('button[aria-label="Previous day"]').click();
    expect(staleDaily.cancelled).toBe(true); expect(staleHeart.cancelled).toBe(true);
    http.expectOne(r => r.url === '/api/wellness/daily' && r.params.get('end') === '2026-11-12').flush([]);
    http.expectOne(r => r.url === '/api/wellness/heart-rate/day' && r.params.get('date') === '2026-11-11').flush([]);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('No all-day heart-rate readings'); http.verify();
  });
  it('keeps daily history available when heart-rate loading fails and offers a retry', () => {
    const fixture = TestBed.createComponent(Health); fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/wellness/collection').flush(collection);
    http.expectOne(r => r.url === '/api/wellness/daily').flush([day]);
    http.expectOne(r => r.url === '/api/wellness/heart-rate/day').flush({}, { status: 500, statusText: 'Error' });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[role=alert]').textContent).toContain('Could not load heart-rate');
    expect(fixture.nativeElement.querySelector('.history-table')).not.toBeNull();
    http.verify();
  });
});
