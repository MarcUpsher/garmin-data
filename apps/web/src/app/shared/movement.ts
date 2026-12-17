import { Injectable, signal } from '@angular/core';

export interface MovementDay {
  calendarDate: string; totalSteps: number | null; partial: boolean;
  estimatedKm: number | null; recordedKm: number; estimatedWalkingKm: number | null;
  method: string; reason: string | null;
}
export interface MovementBucket {
  startDate: string; endDate: string; label: string; estimatedKm: number | null; totalSteps: number | null;
  recordedKm: number; estimatedWalkingKm: number | null;
  completeDays: number; partialDays: number; missingDays: number; stepOnlyDays: number;
}
export interface MovementResponse { rangeStart: string; rangeEnd: string; stepLength: number; days: MovementDay[]; buckets: MovementBucket[]; }

@Injectable({ providedIn: 'root' })
export class MovementSettings {
  readonly stepLength = signal(this.read());
  private read(): number {
    try { const value = Number(localStorage.getItem('garmin.walking-step-length')); return this.valid(value) ? value : .75; }
    catch { return .75; }
  }
  valid(value: number): boolean { return Number.isFinite(value) && value >= .2 && value <= 1.5; }
  set(value: string): boolean {
    const number = Number(value);
    if (!this.valid(number)) return false;
    this.stepLength.set(number);
    try { localStorage.setItem('garmin.walking-step-length', String(number)); } catch { /* Session setting still works. */ }
    return true;
  }
}
export function movementMethod(day: MovementDay): string {
  return day.method === 'combined' ? 'Recorded activity + walking estimate'
    : day.method === 'steps-only' ? 'Step-only estimate'
    : day.method === 'walking-estimate' ? 'Walking estimate' : 'No daily step total';
}
