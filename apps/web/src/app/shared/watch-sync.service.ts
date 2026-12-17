import { HttpClient, HttpErrorResponse, HttpEventType } from '@angular/common/http';
import { inject, Injectable, signal } from '@angular/core';
import { map, Subject } from 'rxjs';
import { SyncResult } from './activity.models';

const progressMessages = {
  checkingUsb: 'Checking for a Garmin watch mounted over USB…',
  watch: 'Syncing workouts and watch data over USB…',
  bluetooth: 'No watch mounted over USB. Syncing workouts and watch data over Bluetooth…',
  connect: 'Pulling daily steps from Garmin Connect…',
  movement: 'Updating movement trend…',
  performance: 'Updating running performance trend…',
};

type SyncEvent = { phase: keyof typeof progressMessages } | { result: SyncResult } | { error: string };
type NoticeKind = 'progress' | 'success' | 'warning' | 'error';

@Injectable({ providedIn: 'root' })
export class WatchSyncService {
  private readonly http = inject(HttpClient);
  private readonly finished = new Subject<SyncResult | null>();
  private readonly currentPhase = signal<keyof typeof progressMessages | null>(null);
  private readonly currentNotice = signal<{ message: string; kind: NoticeKind } | null>(null);
  private noticeTimeout?: ReturnType<typeof setTimeout>;
  readonly phase = this.currentPhase.asReadonly();
  readonly notice = this.currentNotice.asReadonly();
  readonly finished$ = this.finished.asObservable();

  start(): void {
    if (this.phase()) return;
    this.showProgress('checkingUsb');
    let offset = 0;
    let refreshOnError = false;
    let outcome: { result: SyncResult } | { error: string } | undefined;

    this.http.post('/api/sync', {}, {
      params: { progress: true },
      observe: 'events',
      responseType: 'text',
      reportDownloadProgress: true,
    }).pipe(map(event => {
      if (event.type !== HttpEventType.DownloadProgress && event.type !== HttpEventType.Response) return;
      const body = event.type === HttpEventType.Response ? event.body ?? '' : event.partialText ?? '';
      const end = body.lastIndexOf('\n') + 1;
      if (end <= offset) return;
      const messages = body.slice(offset, end - 1).split('\n').map(line => JSON.parse(line) as SyncEvent);
      offset = end;
      return messages;
    })).subscribe({
      next: messages => {
        for (const message of messages ?? []) {
          if ('phase' in message) {
            refreshOnError = true;
            this.showProgress(message.phase);
          } else {
            outcome = message;
          }
        }
      },
      error: (response: unknown) => {
        this.showFailure(this.errorMessage(response), refreshOnError);
      },
      complete: () => {
        if (!outcome || 'error' in outcome) {
          this.showFailure(outcome?.error ?? 'Watch sync ended before completion. Sync again to finish updating.', refreshOnError);
          return;
        }
        const { result } = outcome;
        const hasWarnings = result.failed || result.wellness?.failed || result.movement.errors.length;
        this.currentPhase.set(null);
        const sourceError = result.bluetooth?.error ?? result.connectSteps?.error;
        if (sourceError) {
          this.showNotice(`Trends updated. ${sourceError}`, 'warning');
        } else {
          if (hasWarnings) {
            this.showNotice('Sync finished with warnings. Trends updated.', 'warning');
          } else {
            const completed = result.bluetooth ? 'Bluetooth synced.' : result.mount ? 'Watch synced over USB.' : 'Garmin Connect synced.';
            const steps = result.wellness?.measurements['steps-counter'];
            const changed = (steps?.imported ?? 0) + (steps?.updated ?? 0);
            const workouts = result.imported
              ? `${result.imported} new ${result.imported === 1 ? 'workout' : 'workouts'}.` : 'No new workouts.';
            const stepSummary = changed
              ? `${changed} step ${changed === 1 ? 'reading' : 'readings'} saved.` : 'No new step readings.';
            const detail = result.bluetooth ? ` ${workouts} ${stepSummary}` : '';
            this.showNotice(`${completed}${detail} Trends updated.`, 'success');
          }
        }
        this.finished.next(result);
      },
    });
  }

  private showProgress(phase: keyof typeof progressMessages): void {
    if (this.phase() === phase) return;
    this.currentPhase.set(phase);
    this.showNotice(progressMessages[phase], 'progress');
  }

  private showFailure(message: string, refresh: boolean): void {
    this.currentPhase.set(null);
    this.showNotice(message, 'error');
    if (refresh) this.finished.next(null);
  }

  dismissNotice(): void {
    clearTimeout(this.noticeTimeout);
    this.currentNotice.set(null);
  }

  private showNotice(message: string, kind: NoticeKind): void {
    clearTimeout(this.noticeTimeout);
    this.currentNotice.set({ message, kind });
    if (kind === 'success') this.noticeTimeout = setTimeout(() => this.dismissNotice(), 8000);
  }

  private errorMessage(response: unknown): string {
    if (response instanceof HttpErrorResponse && typeof response.error === 'string') {
      try {
        const body = JSON.parse(response.error);
        if (body?.message || body?.detail) return body.message ?? body.detail;
      } catch { /* The server may return a non-JSON error. */ }
    }
    return 'Could not complete watch sync. Check that the watch is mounted, then try again.';
  }
}
