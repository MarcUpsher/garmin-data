import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { HttpEventType, provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { WatchSyncService } from '../shared/watch-sync.service';
import { ActivityList } from './activity-list';
import { routes } from '../app.routes';

describe('ActivityList', () => {
  beforeEach(async () => {
    localStorage.removeItem('garmin-theme');
    await TestBed.configureTestingModule({
      imports: [ActivityList],
      providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()],
    })
      .compileComponents();
  });

  it('should create the app', () => {
    const fixture = TestBed.createComponent(ActivityList);
    const app = fixture.componentInstance;
    expect(app).toBeTruthy();
  });

  it('loads and displays the activity list', async () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const activitiesRequest = http.expectOne((request) => request.url === '/api/activities');
    expect(activitiesRequest.request.params.get('type')).toBe('running');
    expect(activitiesRequest.request.params.get('hidden')).toBe('false');
    activitiesRequest.flush({
      items: [], totalCount: 753, page: 1, pageSize: 25,
    });
    await fixture.whenStable();
    fixture.detectChanges();
    const compiled = fixture.nativeElement as HTMLElement;
    expect(compiled.querySelector('h1')?.textContent).toContain('Activities');
    expect(compiled.querySelector('.count-number')?.textContent).toContain('753');
    expect((fixture.componentInstance as any).darkTheme()).toBe(true);
  });

  it('combines the selected weekday with the current activity type', async () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne((request) => request.url === '/api/activities').flush({
      items: [], totalCount: 0, page: 1, pageSize: 25,
    });
    await fixture.whenStable();

    (fixture.componentInstance as unknown as { changeDay: (day: number | '') => void }).changeDay(0);
    const sundayRequest = http.expectOne((request) => request.url === '/api/activities'
      && request.params.get('dayOfWeek') === '0');
    expect(sundayRequest.request.params.get('type')).toBe('running');
    sundayRequest.flush({ items: [], totalCount: 0, page: 1, pageSize: 25 });
    await fixture.whenStable();
    http.expectOne('/api/sync/usb').flush({ ready: false });
    http.verify();
  });

  it('loads hidden activities when the visibility filter is toggled', async () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne((request) => request.url === '/api/activities').flush({
      items: [], totalCount: 0, page: 1, pageSize: 25,
    });
    await fixture.whenStable();

    (fixture.componentInstance as unknown as { changeVisibility: (hidden: boolean) => void }).changeVisibility(true);
    const hiddenRequest = http.expectOne((request) => request.url === '/api/activities'
      && request.params.get('hidden') === 'true');
    expect(hiddenRequest.request.params.get('type')).toBe('running');
    hiddenRequest.flush({ items: [], totalCount: 0, page: 1, pageSize: 25 });
    await fixture.whenStable();
    http.expectOne('/api/sync/usb').flush({ ready: false });
    http.verify();
  });

  it('updates an activity visibility flag and reloads the list', async () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne((request) => request.url === '/api/activities').flush({
      items: [], totalCount: 1, page: 1, pageSize: 25,
    });
    await fixture.whenStable();

    (fixture.componentInstance as unknown as { setActivityHidden: (id: number, hidden: boolean) => void })
      .setActivityHidden(42, true);
    const update = http.expectOne('/api/activities/42/hidden');
    expect(update.request.method).toBe('PUT');
    expect(update.request.body).toEqual({ isHidden: true });
    update.flush(null);

    const reload = http.expectOne((request) => request.url === '/api/activities'
      && request.params.get('hidden') === 'false');
    reload.flush({ items: [], totalCount: 0, page: 1, pageSize: 25 });
    await fixture.whenStable();
    http.expectOne('/api/sync/usb').flush({ ready: false });
    http.verify();
  });

  it('toggles and remembers the light theme preference', async () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne((request) => request.url === '/api/activities').flush({
      items: [], totalCount: 0, page: 1, pageSize: 25,
    });
    await fixture.whenStable();
    fixture.detectChanges();

    const themeButton = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('.theme-toggle')!;
    themeButton.click();
    fixture.detectChanges();
    expect((fixture.componentInstance as any).darkTheme()).toBe(false);
    expect(localStorage.getItem('garmin-theme')).toBe('light');
    http.expectOne('/api/sync/usb').flush({ ready: false });
    http.verify();
  });

  it('shows sync and trend progress before reloading the activity list', async () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne((request) => request.url === '/api/activities').flush({
      items: [], totalCount: 0, page: 1, pageSize: 25,
    });
    await fixture.whenStable();
    fixture.detectChanges();

    http.expectOne('/api/sync/usb').flush({ ready: true });
    fixture.detectChanges();
    const notice = TestBed.inject(WatchSyncService).notice;
    const syncButton = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('.sync-button')!;
    syncButton.click();
    fixture.detectChanges();
    const syncRequest = http.expectOne('/api/sync?progress=true');
    expect(syncRequest.request.method).toBe('POST');
    expect(syncButton.disabled).toBe(true);
    expect(notice()?.message).toBe('Checking for a Garmin watch mounted over USB…');
    expect(syncButton.textContent).toContain('Checking USB…');

    let stream = '{"phase":"watch"}\n';
    syncRequest.event({ type: HttpEventType.DownloadProgress, loaded: stream.length, partialText: stream });
    expect(notice()?.message).toBe('Syncing workouts and watch data over USB…');

    stream += '{"phase":"movement"}\n';
    syncRequest.event({ type: HttpEventType.DownloadProgress, loaded: stream.length, partialText: stream });
    expect(notice()?.message).toBe('Updating movement trend…');

    stream += '{"phase":"perf';
    syncRequest.event({ type: HttpEventType.DownloadProgress, loaded: stream.length, partialText: stream });
    expect(notice()?.message).toBe('Updating movement trend…');
    stream += 'ormance"}\n';
    syncRequest.event({ type: HttpEventType.DownloadProgress, loaded: stream.length, partialText: stream });
    expect(notice()?.message).toBe('Updating running performance trend…');
    http.expectNone(request => request.url === '/api/activities');

    const result = {
      imported: 1, skipped: 4, failed: 0, recordCount: 10, lapCount: 2, filesScanned: 5,
      filesHashed: 1, errors: [], mount: '/media/watch',
      movement: { examined: 1, updated: 1, missing: 0, errors: [] },
      performance: { activitiesProcessed: 1, effortsUpdated: 5, algorithmVersion: 3 },
    };
    syncRequest.flush(stream + JSON.stringify({ result }) + '\n');
    expect(notice()?.message).toBe('Watch synced over USB. Trends updated.');
    http.expectOne((request) => request.url === '/api/activities').flush({
      items: [], totalCount: 1, page: 1, pageSize: 25,
    });
    await fixture.whenStable();
    fixture.detectChanges();

    expect(syncButton.disabled).toBe(false);
    expect((fixture.nativeElement as HTMLElement).querySelector('.sync-notice')?.textContent)
      .toContain('imported 1 new activity');
    http.expectOne('/api/sync/usb').flush({ ready: true });
    http.verify();
  });

  it('shows errors returned before the sync starts and disables sync after unplugging', () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(request => request.url === '/api/activities').flush({ items: [], totalCount: 0 });
    http.expectOne('/api/sync/usb').flush({ ready: true });
    fixture.detectChanges();
    const notice = TestBed.inject(WatchSyncService).notice;
    const syncButton = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('.sync-button')!;
    syncButton.click();
    http.expectOne('/api/sync?progress=true').flush('{"message":"No mounted Garmin watch found."}', {
      status: 409, statusText: 'Conflict',
    });
    http.expectOne('/api/sync/usb').flush({ ready: false });
    fixture.detectChanges();
    expect(notice()?.message).toBe('No mounted Garmin watch found.');
    expect(syncButton.disabled).toBe(true);
    http.verify();
  });

  it('requires a readable USB watch and fails closed if discovery fails', () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(request => request.url === '/api/activities').flush({ items: [], totalCount: 0 });
    const button = fixture.nativeElement.querySelector('.sync-button') as HTMLButtonElement;
    expect(button.disabled).toBe(true);
    http.expectOne('/api/sync/usb').flush({ ready: false });
    fixture.detectChanges();
    button.click();
    http.expectNone('/api/sync?progress=true');
    document.dispatchEvent(new Event('visibilitychange'));
    http.expectOne('/api/sync/usb').flush({ ready: true });
    fixture.detectChanges();
    expect(button.disabled).toBe(false);
    document.dispatchEvent(new Event('visibilitychange'));
    http.expectOne('/api/sync/usb').flush(null, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();
    expect(button.disabled).toBe(true);
    http.verify();
  });

  it('refreshes once on automatic completion and shows the last result', () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const page = { items: [], totalCount: 0 };
    http.expectOne(request => request.url === '/api/activities').flush(page);
    http.expectOne('/api/sync/usb').flush({ ready: true, running: true });
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('.sync-button').disabled).toBe(true);
    const last = { automatic: true, status: 'success', imported: 1, at: '2026-12-18T11:00:00Z' };
    for (let i = 0; i < 2; i++) {
      document.dispatchEvent(new Event('visibilitychange'));
      http.expectOne('/api/sync/usb').flush({ ready: true, last });
      if (!i) http.expectOne(request => request.url === '/api/activities').flush(page);
    }
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('1 new activity');
    expect(fixture.nativeElement.querySelector('.sync-button').disabled).toBe(false);
    http.verify();
  });
});
