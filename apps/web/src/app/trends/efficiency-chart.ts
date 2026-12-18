import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { RunningEfficiencyPoint, RunningEfficiencyRun } from '../shared/activity.models';

const dayMilliseconds = 86_400_000;
const referenceScore = 100;

interface Position {
  x: number;
  y: number;
}

interface ChartRun extends Position {
  run: RunningEfficiencyRun;
  score: number;
  date: number;
  offset: number;
}

@Component({
  selector: 'app-efficiency-chart',
  imports: [DatePipe, DecimalPipe],
  templateUrl: './efficiency-chart.html',
  styleUrl: './efficiency-chart.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class EfficiencyChart {
  readonly points = input.required<readonly RunningEfficiencyPoint[]>();
  readonly rangeStart = input<string>();
  readonly rangeEnd = input<string>();
  readonly goal = input<number | null>(null);
  readonly selectedId = input<number | null>(null);
  readonly selectRun = output<RunningEfficiencyRun>();

  protected readonly chart = computed(() => {
    const days = this.points()
      .map(point => {
        const date = chartDate(point.date);
        const runs = point.runs.flatMap(run => validScore(run.score) ? [{ run, date, score: run.score }] : []);
        return { point, date, runs };
      })
      .filter(day => Number.isFinite(day.date) && day.runs.length)
      .sort((a, b) => a.date - b.date);
    const runs = days.flatMap(day => day.runs);
    if (!runs.length) return null;

    const requestedStart = chartDate(this.rangeStart());
    const requestedEnd = chartDate(this.rangeEnd()) - dayMilliseconds; // API end is exclusive.
    const first = runs[0].date;
    const last = runs[runs.length - 1].date;
    const start = Number.isFinite(requestedStart) ? Math.min(first, requestedStart) : first;
    const end = Number.isFinite(requestedEnd) ? Math.max(last, requestedEnd) : last;
    const atX = (date: number) => end > start ? 100 * (date - start) / (end - start) : 50;
    const contributingDays = days.filter(day => day.runs.some(({ run }) => !run.manuallyExcluded));
    const scores = runs.map(run => run.score);
    for (const { point } of contributingDays) {
      if (point.trailing.count >= 3 && validScore(point.trailing.median)) scores.push(point.trailing.median);
    }
    const goal = this.goal();
    if (validScore(goal)) scores.push(goal);
    const scale = scoreScale(scores);
    const atY = (score: number) => 100 * (scale.high - score) / (scale.high - scale.low);
    const referenceY = atY(referenceScore);
    const markers: ChartRun[] = runs.map(item => ({ ...item, x: atX(item.date), y: atY(item.score), offset: 0 }));
    separateCoincidentRuns(markers);

    const segments: Position[][] = [];
    let segment: Position[] = [];
    let previousDate: number | null = null;
    for (const { point, date } of contributingDays) {
      const median = point.trailing.median;
      if (point.breakBefore || (previousDate !== null && date - previousDate >= 28 * dayMilliseconds)
          || point.trailing.count < 3 || !validScore(median)) {
        segment = [];
      }
      if (point.trailing.count >= 3 && validScore(median)) {
        if (!segment.length) segments.push(segment);
        segment.push({ x: atX(date), y: atY(median) });
      }
      previousDate = date;
    }

    const dateSpan = Math.round((end - start) / dayMilliseconds);
    const dateTickCount = Math.min(5, dateSpan + 1);
    const dateTicks = Array.from({ length: dateTickCount }, (_, i) => {
      const date = start + dayMilliseconds * Math.round(dateSpan * i / Math.max(1, dateTickCount - 1));
      return { date, x: atX(date) };
    });
    const valueTicks = scale.ticks.map(value => ({ value, y: atY(value) }))
      .filter(tick => tick.value === referenceScore || Math.abs(tick.y - referenceY) > 5);
    if (!valueTicks.some(tick => tick.value === referenceScore)) {
      valueTicks.push({ value: referenceScore, y: referenceY });
    }

    return {
      markers,
      valueTicks,
      dateTicks,
      referenceY,
      goalY: validScore(goal) ? atY(goal) : null,
      hasFlags: runs.some(({ run }) => run.qualityWarning && !run.manuallyExcluded),
      hasExclusions: runs.some(({ run }) => run.manuallyExcluded),
      crossesYears: new Date(start).getUTCFullYear() !== new Date(end).getUTCFullYear(),
      medianPath: segments.filter(line => line.length > 1)
        .flatMap(line => line.map((p, index) => `${index ? 'L' : 'M'}${p.x} ${p.y}`)).join(' '),
      isolatedMedians: segments.filter(line => line.length === 1).map(line => line[0]),
    };
  });

  protected activate(event: MouseEvent, marker: ChartRun, plot: HTMLElement, markers: ChartRun[]): void {
    // A touch near crowded points can land on an overlapping button. Resolve it to the closest dot.
    const bounds = plot.getBoundingClientRect();
    if (!event.detail || !bounds.width || !bounds.height) {
      this.selectRun.emit(marker.run);
      return;
    }

    const x = event.clientX - bounds.left;
    const y = event.clientY - bounds.top;
    const error = (candidate: ChartRun) =>
      (x - (candidate.x / 100 * bounds.width + candidate.offset)) ** 2
      + (y - candidate.y / 100 * bounds.height) ** 2;
    const target = markers.reduce((closest, candidate) => error(candidate) < error(closest) ? candidate : closest, marker);
    this.selectRun.emit(target.run);
  }
}

function chartDate(date: string | undefined): number {
  return date ? Date.parse(`${date}T00:00:00Z`) : NaN;
}

function validScore(score: number | null): score is number {
  return score !== null && Number.isFinite(score) && score > 0;
}

function scoreScale(scores: number[]): { low: number; high: number; ticks: number[] } {
  let min = referenceScore;
  let max = referenceScore;
  for (const score of scores) {
    min = Math.min(min, score);
    max = Math.max(max, score);
  }
  const pad = Math.max(1, (max - min) * .1);
  const lower = Math.max(0, min - pad);
  const upper = max + pad;
  const ideal = (upper - lower) / 4;
  const magnitude = 10 ** Math.floor(Math.log10(ideal));
  const step = ([1, 2, 5, 10].find(value => value * magnitude >= ideal) ?? 10) * magnitude;
  const low = Math.floor(lower / step) * step;
  const high = Math.ceil(upper / step) * step;
  const ticks = Array.from({ length: Math.round((high - low) / step) + 1 }, (_, i) => low + i * step);
  return { low, high, ticks };
}

function separateCoincidentRuns(markers: ChartRun[]): void {
  const positions = new Map<string, ChartRun[]>();
  for (const marker of markers) {
    const key = `${marker.date}:${marker.score}`;
    const colocated = positions.get(key);
    if (colocated) colocated.push(marker);
    else positions.set(key, [marker]);
  }
  for (const markers of positions.values()) {
    markers.sort((a, b) => a.run.activityId - b.run.activityId);
    markers.forEach((marker, i) => {
      marker.offset = 8 * (i - (markers.length - 1) / 2);
    });
  }
}
