import { HttpClient, HttpErrorResponse, HttpEventType } from '@angular/common/http';
import { inject, Injectable, signal } from '@angular/core';
import { catchError, exhaustMap, fromEvent, interval, map, merge, of, shareReplay, startWith, Subject, switchMap, tap } from 'rxjs';
import { SyncResult } from './activity.models';

const progressMessages = {
  checkingUsb: 'Checking for a Garmin watch mounted over USB…',
  watch: 'Syncing workouts and watch data over USB…',
  movement: 'Updating movement trend…',
  performance: 'Updating running performance trend…',
};

interface UsbOutcome {
  at: string;
  automatic: boolean;
  status: 'success' | 'warning' | 'failed' | 'retrying';
  imported: number;
}

interface UsbStatus {
  ready: boolean;
  running?: boolean;
  automatic?: boolean;
  last?: UsbOutcome | null;
}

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

  private readonly recheckUsb = new Subject<void>();
  readonly lastSync = signal<UsbOutcome | null>(null);
  readonly backgroundBusy = signal(false);
  private observed = false;
  readonly usbReady$ = fromEvent(document, 'visibilitychange').pipe(
    startWith(null),
    switchMap(() => document.hidden ? of(false) : merge(interval(3000), this.recheckUsb).pipe(
      startWith(null),
      exhaustMap(() => this.http.get<UsbStatus>('/api/sync/usb', { timeout: 5000 }).pipe(
        tap(status => this.observe(status)),
        map(status => status.ready === true),
        catchError(() => {
          this.backgroundBusy.set(false);
          return of(false);
        }),
      )),
    )),
    shareReplay({ bufferSize: 1, refCount: true }),
  );

  private observe(status: UsbStatus): void {
    this.backgroundBusy.set(!!status.running);
    const last = status.last;
    const previous = this.lastSync();
    if (last) this.lastSync.set(last);
    if (this.observed && last?.automatic && last.at !== previous?.at) {
      this.finished.next(null);
      if (!this.phase()) {
        if (last.status === 'success') {
          this.showNotice(`Automatic USB sync complete. ${last.imported} new ${last.imported === 1 ? 'activity' : 'activities'}.`, 'success');
        } else {
          this.showNotice(last.status === 'retrying' ? 'USB sync interrupted. Retrying…'
            : 'Automatic USB sync needs attention. Check the watch and try Sync watch.', 'warning');
        }
      }
    }
    this.observed = true;
  }

  start(): void {
    if (this.phase() || this.backgroundBusy()) return;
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
        if (hasWarnings) {
          this.showNotice('Sync finished with warnings. Trends updated.', 'warning');
        } else {
          this.showNotice('Watch synced over USB. Trends updated.', 'success');
        }
        this.recheckUsb.next();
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
    this.recheckUsb.next();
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
