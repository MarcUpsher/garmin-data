import { compareRuns, HistoryRun, HistorySnapshot } from './historical-performance';

function run(id: number, overrides: Partial<HistoryRun> = {}): HistoryRun {
  return {
    activityId: id, date: '2026-11-15', distanceMeters: 6000, heartRateBpm: 165,
    rawSpeedMetersPerSecond: 1000 / 300, terrainFactor: 1.05, rawSpeedAt165: 3,
    terrainSpeedAt165: 3.2, qualityWarning: null, sessionExcluded: false, repairedTimestamp: false,
    ...overrides,
  };
}

function snapshot(runs: HistoryRun[]): HistorySnapshot {
  return {
    years: [2018, 2026].map(year => ({
      year, runCount: 10, cleanRunCount: 7, usableRunCount: 8, terrainRunCount: 6, distanceMeters: 60000,
    })),
    runs, exclusionCounts: {},
  };
}

describe('Historical performance', () => {
  const today = '2026-12-17';
  it('retains distance totals and missing years while applying coverage and HR checks', () => {
    const data = snapshot([run(1), run(2, { qualityWarning: 'Low' }), run(3, { sessionExcluded: true }),
      run(4, { terrainFactor: null }), run(5, { heartRateBpm: 171 }), run(6, { distanceMeters: 8000 })]);
    const view = compareRuns(data, 'pace', 'six', true, true, today);
    expect(view.groups.length).toBe(9);
    expect(view.groups[1].volume).toBeUndefined();
    expect(view.latest.volume?.runCount).toBe(10);
    expect(view.latest.runs.map(r => r.activityId)).toEqual([1]);
    expect(view.latest.value).toBeNull();
    expect(compareRuns(data, 'pace', 'six', false, true, today).latest.runs.length).toBe(2);
    expect(compareRuns(data, 'any', 'eight', false, true, today).latest.runs.length).toBe(1);
  });

  it('uses two calendar months only in the current year and suppresses small samples', () => {
    const runs = [1,2,3,4,5].map(i => run(i, { date: '2018-04-15' }));
    runs.push(...[6,7,8,9].map(i => run(i)), run(10, { date: '2026-10-31' }));
    const data = snapshot(runs);
    const recent = compareRuns(data, 'pace', 'six', false, true, today);
    expect(recent.groups[0].value).toBe(300);
    expect(recent.latest.value).toBeNull();
    expect(compareRuns(data, 'pace', 'six', false, false, today).latest.value).toBe(300);
    expect(compareRuns(data, 'pace', 'six', true, false, today).latest.value).toBeCloseTo(300 / 1.05);
  });

  it('uses the chosen pace to match HR, and never substitutes raw speed for missing models', () => {
    const data = snapshot([run(1), run(2, { terrainSpeedAt165: null })]);
    expect(compareRuns(data, 'heart', 'six', false, true, today).latest.runs.length).toBe(2);
    expect(compareRuns(data, 'heart', 'six', true, true, today).latest.runs.length).toBe(0);
    const model = compareRuns(data, 'model', 'six', true, true, today);
    expect(model.latest.runs.length).toBe(1);
    expect(model.latest.runs[0].value).toBe(312.5);
  });
});
