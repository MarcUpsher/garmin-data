import { TestBed } from '@angular/core/testing';
import { RunningEfficiencyPoint, RunningEfficiencyRun } from '../shared/activity.models';
import { EfficiencyChart } from './efficiency-chart';

function run(activityId: number, date: string, score = 100): RunningEfficiencyRun {
  return {
    activityId,
    date,
    score,
    isRetrospective: false,
    fullDistanceMeters: 6000,
    routeDifficulty: 100,
    observedHeartRateBpm: 155,
    restingHeartRateBpm: 55,
    fullPaceSecondsPerKm: 330,
    adjustedPaceSecondsPerKm: 328,
    expectedPaceSecondsPerKm: 330,
  };
}

function point(date: string, runs: RunningEfficiencyRun[], median: number | null = null, breakBefore = false): RunningEfficiencyPoint {
  return { date, runs, breakBefore, trailing: { start: date, end: date, count: median === null ? 1 : 3, median } };
}

describe('EfficiencyChart', () => {
  function render(points: RunningEfficiencyPoint[], rangeStart?: string, rangeEnd?: string) {
    const fixture = TestBed.createComponent(EfficiencyChart);
    fixture.componentRef.setInput('points', points);
    if (rangeStart) fixture.componentRef.setInput('rangeStart', rangeStart);
    if (rangeEnd) fixture.componentRef.setInput('rangeEnd', rangeEnd);
    fixture.detectChanges();
    return { fixture, element: fixture.nativeElement as HTMLElement };
  }

  it('plots the date range, one score point per run and a 100 reference', () => {
    const { element } = render(
      [point('2026-06-21', [run(1, '2026-06-21', 100), run(2, '2026-06-21', 101.276)])],
      '2026-06-01', '2026-08-21',
    );
    const markers = element.querySelectorAll<HTMLButtonElement>('.run-point');
    expect(markers).toHaveLength(2);
    expect(markers[0].style.left).toContain('25%');
    expect(markers[1].getAttribute('aria-label')).toContain('score 101.3');
    expect(element.querySelector('.reference-line')).not.toBeNull();
    expect(element.querySelector('.reference-label')?.textContent?.trim()).toBe('100');
  });

  it('breaks the trailing median line at a gap of 28 days and leaves missing medians blank', () => {
    const dates = ['2026-06-01', '2026-06-08', '2026-07-06', '2026-07-13', '2026-07-20', '2026-07-27'];
    const { element } = render(dates.map((date, i) => point(date, [run(i + 1, date)], i === 4 ? null : 103)));
    const path = element.querySelector('.median-line')?.getAttribute('d') ?? '';
    expect(path.match(/M/g)).toHaveLength(2);
    expect(path.match(/L/g)).toHaveLength(2);
    expect(element.querySelectorAll('.median-dot')).toHaveLength(1);
    expect(element.querySelectorAll('.run-point')).toHaveLength(6);
  });

  it('opens a run using a native button and identifies the current selection', () => {
    const model = run(7, '2026-06-01', 105);
    const { fixture, element } = render([point(model.date, [model])]);
    const selected: RunningEfficiencyRun[] = [];
    fixture.componentInstance.selectRun.subscribe(value => selected.push(value));
    fixture.componentRef.setInput('selectedId', 7);
    fixture.detectChanges();

    const marker = element.querySelector<HTMLButtonElement>('button.run-point')!;
    expect(marker.type).toBe('button');
    expect(marker.getAttribute('aria-current')).toBe('true');
    expect(marker.classList.contains('selected')).toBe(true);
    marker.focus();
    expect(document.activeElement).toBe(marker);
    marker.click();
    expect(selected).toEqual([model]);
  });

  it('separates coincident runs and uses the nearest marker when hit targets overlap', () => {
    const date = '2026-06-01';
    const a = run(1, date);
    const b = run(2, date);
    const { fixture, element } = render([point(date, [a, b])]);
    const selected: RunningEfficiencyRun[] = [];
    fixture.componentInstance.selectRun.subscribe(value => selected.push(value));
    const markers = element.querySelectorAll<HTMLButtonElement>('.run-point');
    expect(markers[0].style.left).not.toBe(markers[1].style.left);
    vi.spyOn(element.querySelector<HTMLElement>('.plot')!, 'getBoundingClientRect')
      .mockReturnValue(new DOMRect(0, 0, 300, 160));

    markers[0].dispatchEvent(new MouseEvent('click', { clientX: 154, clientY: 80, detail: 1, bubbles: true }));
    expect(selected).toEqual([b]);
  });

  it('leaves the chart empty when there are no supported scores', () => {
    const { element } = render([point('2026-06-01', [], 100)]);
    expect(element.querySelector('figure')).toBeNull();
  });

  it('marks flags as counted and keeps excluded scores selectable without bridging median gaps', () => {
    const dates = ['2026-06-01', '2026-06-08', '2026-06-22', '2026-07-06', '2026-07-13'];
    const rows = dates.map((date, i) => run(i + 1, date));
    rows[0].qualityWarning = 'Large score difference from this route’s recent runs.';
    rows[2].manuallyExcluded = true;
    const { fixture, element } = render(rows.map(row => point(row.date, [row], 103)));
    const selection: RunningEfficiencyRun[] = [];
    fixture.componentInstance.selectRun.subscribe(value => selection.push(value));

    expect(element.querySelector('.chart-legend')?.textContent).toContain('Flagged · counts in trend');
    expect(element.querySelector('.run-point.flagged')?.getAttribute('aria-label')).toContain('included in trend');
    expect(element.querySelector('.legend-excluded')).not.toBeNull();
    const excluded = element.querySelector<HTMLButtonElement>('.run-point.excluded')!;
    expect(excluded.getAttribute('aria-label')).toContain('excluded from trend');
    excluded.click();
    expect(selection).toEqual([rows[2]]);
    const path = element.querySelector('.median-line')?.getAttribute('d') ?? '';
    expect(path.match(/M/g)).toHaveLength(2);
    expect(path.match(/L/g)).toHaveLength(2);
  });
});
