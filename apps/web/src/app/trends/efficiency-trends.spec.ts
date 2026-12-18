import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Subject } from 'rxjs';
import { vi } from 'vitest';
import { RunningEfficiencyResponse, RunningEfficiencyRun } from '../shared/activity.models';
import { WatchSyncService } from '../shared/watch-sync.service';
import { EfficiencyTrends } from './efficiency-trends';

const endpoint = '/api/trends/running-efficiency';
const older: RunningEfficiencyRun = {
  activityId: 18, date: '2030-05-26', score: 108.637, isRetrospective: true, fullDistanceMeters: 6000,
  routeDifficulty: 101.17, observedHeartRateBpm: 154.3, restingHeartRateBpm: 48.5,
  fullPaceSecondsPerKm: 313.3, adjustedPaceSecondsPerKm: 306, expectedPaceSecondsPerKm: 333,
};
const newer: RunningEfficiencyRun = {
  ...older, activityId: 29, date: '2030-06-10', score: 111.496, isRetrospective: false,
};
const current = { start: '2030-05-15', end: '2030-06-11', count: 5, median: 109.4498 };
const previous = { start: '2030-04-17', end: '2030-05-14', count: 4, median: 109.1038 };
const response: RunningEfficiencyResponse = {
  status: 'Ready', rangeStart: '2030-01-01', rangeEnd: current.end, distance: 'all',
  modelVersion: 'running-efficiency-v1', terrainVersion: 'fixture', computedAtUtc: '2030-06-11T10:00:00Z',
  reference: { start: '2030-06-01', end: '2030-07-31', runCount: 22,
    minimumHeartRateAboveRest: 98.5, maximumHeartRateAboveRest: 130.3 },
  current, previous, change: .346, latestSupportedRun: newer,
  points: [
    { date: older.date, trailing: { ...current, end: older.date, median: 107.8 }, breakBefore: true, runs: [older] },
    { date: newer.date, trailing: { ...current, end: newer.date }, breakBefore: false, runs: [newer] },
  ],
  exclusionCounts: { EffortOutsideReference: 3, InsufficientHeartRateCoverage: 2 },
};

describe('EfficiencyTrends', () => {
  let sync: Subject<null>;

  beforeEach(async () => {
    sync = new Subject<null>();
    await TestBed.configureTestingModule({
      imports: [EfficiencyTrends],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting(),
        { provide: WatchSyncService, useValue: { finished$: sync.asObservable() } }],
    }).compileComponents();
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('compares the 28-day median with the editable goal and removes the line when cleared', () => {
    const setItem = vi.fn();
    vi.stubGlobal('localStorage', { getItem: () => null, setItem });
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const page = fixture.nativeElement as HTMLElement;
    TestBed.inject(HttpTestingController).expectOne(`${endpoint}?period=6m&distance=all`).flush(response);
    fixture.detectChanges();

    const strip = page.querySelector('.goal-strip')!;
    expect(strip.textContent).toContain('28-day goal 112');
    expect(strip.textContent).toContain('2.55 pts to go');
    const line = page.querySelector('line.goal-line')!;
    expect(line.getAttribute('y1')).toEqual(line.getAttribute('y2'));
    const click = (label: string) => {
      Array.from(strip.querySelectorAll('button')).find(b => b.textContent.trim() === label)!.click();
      fixture.detectChanges();
    };
    click('Edit goal');
    strip.querySelector('input')!.value = '108.25';
    click('Save');
    expect(strip.textContent).toContain('1.20 pts above goal');
    expect(setItem).toHaveBeenCalledWith('garmin.running-efficiency-goal', '108.25');
    click('Edit goal');
    click('Clear goal');
    expect(page.querySelector('line.goal-line')).toBeNull();
    expect(strip.textContent).toContain('Set goal');
  });

  it('shows the API trend assessment alongside the goal', () => {
    vi.stubGlobal('localStorage', { getItem: () => null });
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const trendStatus = {
      label: 'Insufficient evidence',
      explanation: 'Too few supported runs to determine a trend.',
    };
    TestBed.inject(HttpTestingController).expectOne(`${endpoint}?period=6m&distance=all`)
      .flush({ ...response, trendStatus });
    fixture.detectChanges();

    const page = fixture.nativeElement as HTMLElement;
    const status = page.querySelector('.trend-and-goal .trend-status')!;
    expect(status.querySelector('strong')?.textContent).toBe(trendStatus.label);
    expect(status.textContent).toContain(trendStatus.explanation);
    expect(page.querySelector('.trend-and-goal .goal-strip')?.textContent).toContain('28-day goal 112');
  });

  it('renders dated summaries, selects from the table, and opens the selected activity', () => {
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const page = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(`${endpoint}?period=6m&distance=all`).flush(response);
    fixture.detectChanges();

    const summary = page.querySelector('.summary')!;
    expect(summary.textContent).toContain('109.4');
    expect(summary.textContent).toContain('11 Jun 2030');
    expect(summary.textContent).toContain('5 runs');
    expect(summary.textContent).toContain('+0.3 pts');
    expect(summary.textContent).toContain('111.5');
    expect(page.querySelector('.exclusions')!.textContent).toContain('Heart rate above rest outside the reference range');
    expect(page.querySelector('.selected-run h3')!.textContent).toContain('10 Jun 2030');

    const tableRows = [...page.querySelectorAll('tbody tr')];
    expect(tableRows[0].textContent).toContain('10 Jun 2030');
    tableRows[1].querySelector('button')!.click();
    fixture.detectChanges();
    expect(tableRows[1].querySelector('button')!.getAttribute('aria-pressed')).toBe('true');
    const details = page.querySelector('.selected-run')!;
    expect(details.textContent).toContain('26 May 2030');
    expect(details.textContent).toContain('Calculated using a later reference');
    expect(details.textContent).toContain('5:06 /km');
    expect(details.textContent).toContain('1 Jun 2030 – 31 Jul 2030');
    details.querySelector('button')!.click();
    fixture.detectChanges();
    http.expectOne('/api/activities/18').flush({}, { status: 404, statusText: 'Not found' });
    expect(page.querySelector('app-activity-detail')).not.toBeNull();
    http.verify();
  });

  it('shows the selected chart breakdown on a narrow screen without opening the drawer', () => {
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(`${endpoint}?period=6m&distance=all`).flush(response);
    fixture.detectChanges();

    const page = fixture.nativeElement as HTMLElement;
    vi.stubGlobal('matchMedia', () => ({ matches: true }));
    const scroll = vi.fn();
    page.querySelector<HTMLElement>('.selected-run')!.scrollIntoView = scroll;
    page.querySelector<HTMLButtonElement>('app-efficiency-chart .run-point')!.click();
    fixture.detectChanges();
    expect(page.querySelector('.selected-run h3')!.textContent).toContain('26 May 2030');
    expect(scroll).toHaveBeenCalledWith({ block: 'start' });
    expect(page.querySelector('app-activity-detail')).toBeNull();
    http.verify();
  });

  it('keeps distance while changing period or retrying and cancels outdated requests', () => {
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const page = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    const first = http.expectOne(`${endpoint}?period=6m&distance=all`);
    page.querySelectorAll<HTMLButtonElement>('.distance-options button')[2].click();
    fixture.detectChanges();
    expect(first.cancelled).toBe(true);
    const oldPeriod = http.expectOne(`${endpoint}?period=6m&distance=8k`);
    fixture.componentRef.setInput('period', '1y');
    fixture.detectChanges();
    expect(oldPeriod.cancelled).toBe(true);
    http.expectOne(`${endpoint}?period=1y&distance=8k`).flush({}, { status: 500, statusText: 'Error' });
    fixture.detectChanges();
    page.querySelector<HTMLButtonElement>('[role=alert] button')!.click();
    fixture.detectChanges();
    http.expectOne(`${endpoint}?period=1y&distance=8k`).flush({
      ...response, distance: '8k', current: { ...current, count: 0, median: null },
      previous: { ...previous, count: 0, median: null }, change: null, points: [], latestSupportedRun: null,
    });
    fixture.detectChanges();
    expect(page.textContent).toContain('No supported runs in this date range');
    expect(page.querySelectorAll('.summary-item strong')[0].textContent).toBe('—');
    http.verify();
  });

  it('shows the dated last available median and a stale-reference notice', () => {
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(`${endpoint}?period=6m&distance=all`).flush({
      ...response, status: 'ReferenceStale', current: { ...current, median: null, count: 0 }, change: null,
    });
    fixture.detectChanges();
    const page = fixture.nativeElement as HTMLElement;
    expect(page.textContent).toContain('Reference inputs have changed');
    expect(page.textContent).toContain('Last available median was 109.4 on 10 Jun 2030');
    expect(page.textContent).toContain('No supported runs in the 28 days ending 11 Jun 2030');
    http.verify();
  });

  it('excludes and restores a flagged run while keeping the selection through a background rebuild', () => {
    vi.useFakeTimers();
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const page = fixture.nativeElement as HTMLElement;
    const qualityWarning = 'Pace and heart rate differ substantially from similar runs.';
    const flagged = { ...older, qualityWarning };
    const ready = {
      ...response,
      points: [{ ...response.points[0], runs: [flagged] }, response.points[1]],
    };
    const refresh = () => http.expectOne(`${endpoint}?period=6m&distance=all`);
    const action = () => page.querySelector<HTMLButtonElement>('.exclusion-action')!;
    refresh().flush(ready);
    fixture.detectChanges();

    page.querySelector<HTMLButtonElement>('.run-point.flagged')!.click();
    fixture.detectChanges();
    expect(page.querySelector('.selected-run')?.getAttribute('aria-describedby')).toBe('efficiency-quality-warning');
    expect(page.querySelector('#efficiency-quality-warning')?.textContent).toContain(qualityWarning);
    expect(page.querySelector('#efficiency-quality-warning')?.textContent).toContain('Flagged runs still count');

    action().click();
    action().click();
    const exclude = http.expectOne({ method: 'PUT', url: `${endpoint}/18/exclusion` });
    expect(exclude.request.body).toEqual({ excluded: true });
    exclude.flush(null, { status: 204, statusText: 'No Content' });
    fixture.detectChanges();
    refresh().flush({ ...ready, status: 'Building', points: [] });
    fixture.detectChanges();
    expect(page.querySelector('.selected-run h3')?.textContent).toContain('26 May 2030');
    expect(action().getAttribute('aria-disabled')).toBe('true');
    expect(page.textContent).toContain('Updating running efficiency');
    vi.advanceTimersByTime(1500);
    refresh().flush({
      ...ready,
      current: { ...current, count: 4 },
      points: [{ ...ready.points[0], runs: [{ ...flagged, manuallyExcluded: true }] }, ready.points[1]],
      exclusionCounts: { ...ready.exclusionCounts, ManuallyExcluded: 1 },
    });
    fixture.detectChanges();

    expect(page.querySelector('.selected-run h3')?.textContent).toContain('26 May 2030');
    expect(page.querySelector('.selected-run .excluded-label')?.textContent).toContain('Excluded from trend');
    expect(page.querySelector('.run-point.excluded.selected')).not.toBeNull();
    expect(page.querySelector('.exclusions')?.textContent).toContain('Manually excluded from the efficiency trend');
    expect(action().textContent).toContain('Restore to trend');
    action().click();
    const restore = http.expectOne({ method: 'PUT', url: `${endpoint}/18/exclusion` });
    expect(restore.request.body).toEqual({ excluded: false });
    restore.flush(null, { status: 204, statusText: 'No Content' });
    fixture.detectChanges();
    refresh().flush(ready);
    fixture.detectChanges();

    expect(page.querySelector('.selected-run h3')?.textContent).toContain('26 May 2030');
    expect(page.querySelector('.run-point.flagged.selected')).not.toBeNull();
    expect(action().textContent).toContain('Exclude from trend');
    http.verify();
  });

  it('reports an exclusion update failure without changing the run or reloading', () => {
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const page = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(`${endpoint}?period=6m&distance=all`).flush(response);
    fixture.detectChanges();
    page.querySelector<HTMLButtonElement>('.exclusion-action')!.click();
    http.expectOne({ method: 'PUT', url: `${endpoint}/29/exclusion` })
      .flush({}, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();
    expect(page.querySelector('.selected-run [role=alert]')?.textContent).toContain('Could not update');
    expect(page.querySelector('.excluded-label')).toBeNull();
    expect(page.querySelector('.exclusion-action')?.getAttribute('aria-disabled')).toBe('false');
    http.verify();
  });

  it('reloads after watch sync and checks again after the background refresh interval', () => {
    vi.useFakeTimers();
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const request = () => http.expectOne(`${endpoint}?period=6m&distance=all`);
    request().flush(response);
    fixture.detectChanges();
    sync.next(null);
    fixture.detectChanges();
    request().flush(response);
    vi.advanceTimersByTime(6500);
    fixture.detectChanges();
    request().flush({ ...response, status: 'Building', points: [] });
    vi.advanceTimersByTime(1500);
    request().flush(response);
    http.verify();
  });

  it.each([
    ['TerrainUnavailable', 'Local terrain data is unavailable'],
    ['ReferenceRequired', 'Choose a reference period to start scoring runs'],
    ['InsufficientReference', 'The reference period needs at least 20 scorable runs'],
  ])('shows the %s state without an empty chart', (status, message) => {
    const fixture = TestBed.createComponent(EfficiencyTrends);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(`${endpoint}?period=6m&distance=all`).flush({ ...response, status, points: [] });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain(message);
    expect(fixture.nativeElement.querySelector('app-efficiency-chart')).toBeNull();
    http.verify();
  });
});
