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

    stream += '{"phase":"connect"}\n';
    syncRequest.event({ type: HttpEventType.DownloadProgress, loaded: stream.length, partialText: stream });
    expect(notice()?.message).toBe('Pulling daily steps from Garmin Connect…');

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
      connectSteps: { added: 20, updated: 1, error: null },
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
    expect((fixture.nativeElement as HTMLElement).querySelector('.sync-notice')?.textContent)
      .toContain('20 days added, 1 updated');
    http.verify();
  });

  it('shows errors returned before the sync starts and allows retrying', () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(request => request.url === '/api/activities').flush({ items: [], totalCount: 0 });
    const notice = TestBed.inject(WatchSyncService).notice;
    const syncButton = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('.sync-button')!;
    syncButton.click();
    http.expectOne('/api/sync?progress=true').flush('{"message":"No mounted Garmin watch found."}', {
      status: 409, statusText: 'Conflict',
    });
    fixture.detectChanges();
    expect(notice()?.message).toBe('No mounted Garmin watch found.');
    expect(syncButton.disabled).toBe(false);
    http.verify();
  });

  it('shows Bluetooth progress and completion with no USB mount or Connect result', () => {
    const fixture = TestBed.createComponent(ActivityList);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const empty = { items: [], totalCount: 0, page: 1, pageSize: 25 };
    http.expectOne(request => request.url === '/api/activities').flush(empty);
    const notice = TestBed.inject(WatchSyncService).notice;
    (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('.sync-button')!.click();
    const syncRequest = http.expectOne('/api/sync?progress=true');
    expect(notice()?.message).toBe('Checking for a Garmin watch mounted over USB…');
    const phase = '{"phase":"bluetooth"}\n';
    syncRequest.event({ type: HttpEventType.DownloadProgress, loaded: phase.length, partialText: phase });
    expect(notice()?.message).toBe('No watch mounted over USB. Syncing workouts and watch data over Bluetooth…');

    const result = { bluetooth: { error: null }, mount: null, imported: 1, failed: 0, movement: { updated: 0, errors: [] } };
    syncRequest.flush(phase + JSON.stringify({ result }) + '\n');
    expect(notice()?.message).toBe('Bluetooth synced. 1 new workout. No new step readings. Trends updated.');
    http.expectOne(request => request.url === '/api/activities').flush(empty);
    http.verify();
  });
});
