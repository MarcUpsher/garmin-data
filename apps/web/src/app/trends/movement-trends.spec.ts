import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MovementTrends } from './movement-trends';

const day = { calendarDate: '2026-11-10', totalSteps: 10000, partial: false, estimatedKm: 9.5,
  recordedKm: 5, estimatedWalkingKm: 4.5, method: 'combined', reason: null };
const response = { rangeStart: '2026-10-01', rangeEnd: '2026-11-11', stepLength: .75, days: [day], buckets: [
  { startDate: '2026-10-01', endDate: '2026-11-01', label: '2026-10', estimatedKm: null, totalSteps: null, recordedKm: 0, estimatedWalkingKm: null, completeDays: 0, partialDays: 0, missingDays: 31, stepOnlyDays: 0 },
  { startDate: '2026-11-01', endDate: '2026-11-11', label: '2026-11', estimatedKm: 9.5, totalSteps: 10000, recordedKm: 5, estimatedWalkingKm: 4.5, completeDays: 1, partialDays: 0, missingDays: 9, stepOnlyDays: 0 }
] };

describe('Movement trends', () => {
  beforeEach(async () => {
    localStorage.removeItem('garmin.walking-step-length');
    await TestBed.configureTestingModule({ imports: [MovementTrends], providers: [provideHttpClient(), provideHttpClientTesting()] }).compileComponents();
  });
  afterEach(() => localStorage.removeItem('garmin.walking-step-length'));
  it('shows newest periods first with blanks and the daily breakdown', () => {
    const fixture = TestBed.createComponent(MovementTrends); fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(r => r.url === '/api/trends/movement').flush(response); fixture.detectChanges();
    const page = fixture.nativeElement as HTMLElement;
    const periods = page.querySelectorAll<HTMLButtonElement>('.bar-row');
    expect(Array.from(periods, period => period.querySelector('.label')!.textContent?.trim()))
      .toEqual(['2026-11', '2026-10']);
    expect(periods[0].getAttribute('aria-pressed')).toBe('true');
    expect(periods[1].querySelector('.value')!.textContent).toContain('—');
    expect(page.querySelector('tbody')!.textContent).toContain('Recorded activity + walking estimate');
    expect(page.querySelector('tbody')!.textContent).toContain('4.5');
    expect(page.textContent).toContain('40 missing');
    periods[1].click(); fixture.detectChanges();
    expect(page.querySelectorAll('tbody tr')).toHaveLength(0); http.verify();
  });
  it('recalculates with saved step length, validates input and cancels obsolete requests', () => {
    const fixture = TestBed.createComponent(MovementTrends); fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const stale = http.expectOne(r => r.url === '/api/trends/movement');
    const input = fixture.nativeElement.querySelector('input') as HTMLInputElement;
    input.value = '0.8'; input.dispatchEvent(new Event('change')); fixture.detectChanges();
    expect(stale.cancelled).toBe(true);
    http.expectOne(r => r.params.get('stepLength') === '0.8').flush(response); fixture.detectChanges();
    expect(localStorage.getItem('garmin.walking-step-length')).toBe('0.8');
    input.value = '0'; input.dispatchEvent(new Event('change')); fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[role=alert]').textContent).toContain('between 0.2 and 1.5');
    http.expectNone(r => r.url === '/api/trends/movement'); http.verify();
  });
  it('retries a failed request without changing the selected grouping', () => {
    const fixture = TestBed.createComponent(MovementTrends); fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(r => r.url === '/api/trends/movement').flush({}, { status: 500, statusText: 'Error' }); fixture.detectChanges();
    fixture.nativeElement.querySelector('[role=alert] button').click(); fixture.detectChanges();
    http.expectOne(r => r.params.get('bucket') === 'month').flush(response); fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[role=alert]')).toBeNull(); http.verify();
  });
});
