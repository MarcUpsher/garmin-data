import { heartRateChart, HeartRateReading, shiftDate, validDate } from './health.models';

function reading(id: number, time: string, deviceId = 'watch', localTime = time): HeartRateReading {
  return { id, timestampUtc: `2026-11-12T${time}Z`, timestampLocal: `2026-11-12T${localTime}`,
    heartRateBpm: 60 + id, deviceId, archiveId: 1 };
}
describe('Health chart and dates', () => {
  it('leaves gaps open and does not join separate devices or a backwards watch clock', () => {
    const chart = heartRateChart([reading(1, '01:00:00'), reading(2, '01:01:00'), reading(3, '01:10:00'),
      reading(4, '01:11:00', 'other'), reading(5, '01:12:00', 'other', '00:12:00')]);
    expect(chart.segments).toHaveLength(4);
    expect(chart.segments[0]).toContain(' L');
    expect(chart.segments[1]).not.toContain(' L');
    expect(chart.points).toHaveLength(5);
  });
  it('breaks the line when a minute reading is missing', () => {
    expect(heartRateChart([reading(1, '01:00:00'), reading(2, '01:02:00')]).segments).toHaveLength(2);
  });
  it('uses recorded watch time rather than the browser timezone', () => {
    const chart = heartRateChart([reading(1, '01:00:00', 'watch', '12:00:00')]);
    expect(chart.points[0].x).toBe(510);
    expect(chart.points[0].time).toBe('12:00:00');
  });
  it('keeps isolated readings and handles no data without making up a line', () => {
    expect(heartRateChart([]).segments).toEqual([]);
    expect(heartRateChart([reading(1, '01:00:00')]).points).toHaveLength(1);
    expect(heartRateChart([reading(1, '01:00:00')]).segments[0]).not.toContain(' L');
  });
  it('uses calendar dates across month boundaries and validates date controls', () => {
    expect(shiftDate('2024-03-01', -1)).toBe('2024-02-29');
    expect(shiftDate('2026-12-31', 1)).toBe('2027-01-01');
    expect(validDate('2026-02-30')).toBe(false);
    expect(validDate('')).toBe(false);
    expect(validDate('2026-11-12')).toBe(true);
  });
});
