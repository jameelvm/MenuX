import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import en from '../../../../public/i18n/en.json';
import { I18n } from '../../core/i18n';
import { CleanupSettings } from '../../core/platform';
import { VersionCleanup } from './version-cleanup';

const URL = '/api/platform/version-cleanup';
const settings = (over: Partial<CleanupSettings> = {}): CleanupSettings => ({
  enabled: true,
  ageMonths: 12,
  version: 4,
  minAgeMonths: 3,
  maxAgeMonths: 60,
  keepLatest: 10,
  graceDays: 7,
  countedAt: '2026-12-30T03:00:00Z',
  counts: [
    { ageMonths: 6, versions: 142, businesses: 9 },
    { ageMonths: 12, versions: 5, businesses: 1 },
    { ageMonths: 13, versions: 4, businesses: 1 },
  ],
  history: [],
  ...over,
});

describe('VersionCleanup', () => {
  let fixture: ComponentFixture<VersionCleanup>;
  let http: HttpTestingController;
  const root = () => fixture.nativeElement as HTMLElement;
  const button = (text: string) =>
    [...root().querySelectorAll('button')].find((b) => b.textContent!.trim() === text)!;
  const row = (selector: string) =>
    [...root().querySelectorAll(`${selector} td`)].map((c) => c.textContent!.trim());

  async function settle(): Promise<void> {
    await new Promise((done) => setTimeout(done));
    fixture.detectChanges();
  }

  async function open(body: CleanupSettings = settings()): Promise<void> {
    fixture = TestBed.createComponent(VersionCleanup);
    fixture.detectChanges();
    http.expectOne(URL).flush(body);
    await settle();
  }

  function type(text: string): void {
    const field = root().querySelector<HTMLInputElement>('#cleanup-age')!;
    field.value = text;
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }

  function click(text: string): void {
    button(text).click();
    fixture.detectChanges();
  }

  beforeEach(async () => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    const init = TestBed.inject(I18n).init();
    http.expectOne('/i18n/en.json').flush(en);
    await init;
  });

  afterEach(() => http.verify());

  it('shows what a lower age would clean up and saves only after the confirmation', async () => {
    await open();
    expect(row('.cleanup-impact tbody tr:first-child')).toEqual(['5', '1']);
    expect(button('Save').disabled).toBe(true);
    type('6');
    expect(row('.cleanup-new')).toEqual(['142', '9']);
    click('Save');
    expect(root().querySelector('.notice-warning')!.textContent).toContain('7 days later');
    http.expectNone({ method: 'PUT' });

    click('Yes, save');
    const call = http.expectOne({ method: 'PUT', url: URL });
    expect(call.request.body).toEqual({ enabled: true, ageMonths: 6, version: 4 });
    const change = {
      at: '2026-12-30T10:00:00Z',
      by: 'Sasha',
      oldEnabled: true,
      newEnabled: true,
      oldAgeMonths: 12,
      newAgeMonths: 6,
    };
    call.flush(settings({ ageMonths: 6, version: 5, history: [change] }));
    await settle();
    expect(root().querySelector('[role=status]')!.textContent).toContain('Saved');
    expect(root().querySelector('.suspension-history')!.textContent).toContain(
      'From 12 months to 6 months',
    );
    expect(root().querySelector('.cleanup-new')).toBeNull();
  });

  it('refuses an age outside the limits', async () => {
    await open();
    for (const wrong of ['0', '2', '61', '', '6.5', '-6', 'six']) {
      type(wrong);
      expect(root().querySelector('#cleanup-age-error')!.textContent, wrong).toContain('3 to 60');
      expect(button('Save').disabled, wrong).toBe(true);
    }
    root().querySelector('form')!.dispatchEvent(new Event('submit'));
    http.expectNone({ method: 'PUT' });
  });

  it('saves at once when nothing more is cleaned up: a higher age, or off', async () => {
    await open();
    root().querySelector<HTMLButtonElement>('[aria-label="One month more"]')!.click();
    fixture.detectChanges();
    click('Save');
    http.expectOne({ method: 'PUT' }).flush(settings({ ageMonths: 13, version: 5 }));
    await settle();
    click('Off');
    expect(row('.cleanup-new')).toEqual(['0', '0']);
    click('Save');
    const call = http.expectOne({ method: 'PUT' });
    expect(call.request.body).toEqual({ enabled: false, ageMonths: 13, version: 5 });
    call.flush(settings({ enabled: false, ageMonths: 13, version: 6 }));
    await settle();

    click('On'); // starts cleaning up again: asked first
    click('Save');
    expect(root().querySelector('.notice-warning')).not.toBeNull();
    click('Cancel');
    expect(root().querySelector('.notice-warning')).toBeNull();
    expect(button('Save').disabled).toBe(true);
  });

  it('keeps the typed age and shows the latest settings when someone else was faster', async () => {
    await open();
    type('13');
    click('Save');
    http.expectOne({ method: 'PUT' }).flush({}, { status: 409, statusText: 'Conflict' });
    await settle();
    http.expectOne({ method: 'GET', url: URL }).flush(settings({ ageMonths: 6, version: 9 }));
    await settle();
    expect(root().querySelector('[role=alert]')!.textContent).toContain('Someone else');
    expect(root().querySelector<HTMLInputElement>('#cleanup-age')!.value).toBe('13');
    expect(row('.cleanup-impact tbody tr:first-child')).toEqual(['142', '9']);
  });

  it('has a text for every problem', () => {
    for (const kind of ['changed', 'gone', 'failed']) {
      expect(en).toHaveProperty([`cleanup.problem.${kind}`]);
    }
  });

  it('says so when nothing was counted yet, and offers a retry when loading fails', async () => {
    await open(settings({ countedAt: null, counts: [] }));
    expect(root().textContent).toContain('Not counted yet');
    expect(row('.cleanup-impact tbody tr:first-child')).toEqual(['–', '–']);

    fixture = TestBed.createComponent(VersionCleanup);
    fixture.detectChanges();
    http.expectOne(URL).flush({}, { status: 500, statusText: 'Error' });
    await settle();
    click('Try again');
    http.expectOne(URL).flush(settings());
    await settle();
    expect(root().querySelector('form')).not.toBeNull();
  });
});
