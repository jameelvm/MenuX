import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../../public/i18n/en.json';
import { BusinessStore } from '../../core/business';
import { I18n } from '../../core/i18n';
import { MembersApi } from '../../core/members';
import { MenuDraft, MenusApi } from '../../core/menus';
import {
  Publication,
  PublishJob,
  PublishJobStatus,
  PublishRequestResult,
  PublishingApi,
} from '../../core/publishing';
import { PublishPanel } from './publish-panel';

const draft = (over: Partial<MenuDraft> = {}): MenuDraft => ({
  id: 'm1',
  name: { 'en-US': 'Lunch' },
  description: {},
  status: 'draft',
  locationIds: ['l1'],
  schedule: null,
  hasUnpublishedChanges: true,
  draftVersion: 5,
  sections: [],
  updatedAt: '2026-12-19T10:00:00Z',
  ...over,
});

const publication = (over: Partial<Publication> = {}): Publication => ({
  menuId: 'm1',
  status: 'NOT_PUBLISHED',
  publishNumber: null,
  sourceDraftVersion: null,
  locationIds: [],
  publishedAt: null,
  publishedBy: null,
  activeJobId: null,
  ...over,
});

const live = (publishNumber: number, over: Partial<Publication> = {}) =>
  publication({
    status: 'LIVE',
    publishNumber,
    locationIds: ['l1'],
    publishedAt: '2026-12-19T10:00:00Z',
    ...over,
  });

const job = (status: PublishJobStatus, over: Partial<PublishJob> = {}): PublishJob => ({
  jobId: 'j1',
  menuId: 'm1',
  status,
  draftVersion: 5,
  publishNumber: null,
  errors: [],
  ...over,
});

describe('PublishPanel', () => {
  let published: Publication;
  let jobs: (PublishJob | 'offline')[];
  let answers: PublishRequestResult[];
  let requests: { version: number; key: string }[];
  let jobReads: string[];
  let menuNow: MenuDraft;
  let publicationFails: boolean;
  let status: string;
  let fixture: ComponentFixture<PublishPanel>;
  let reloads: number;

  beforeEach(async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    localStorage.clear();
    published = publication();
    jobs = [];
    answers = [];
    requests = [];
    jobReads = [];
    menuNow = draft({ hasUnpublishedChanges: false });
    publicationFails = false;
    status = 'active';
    reloads = 0;
    const api: Partial<PublishingApi> = {
      publication: () =>
        publicationFails ? Promise.reject(new Error('down')) : Promise.resolve(published),
      // The last answer repeats, like a job that doesn't move.
      job: (_, jobId) => {
        jobReads.push(jobId);
        const next = jobs.length > 1 ? jobs.shift()! : jobs[0];
        return next === 'offline' ? Promise.reject(new Error('down')) : Promise.resolve(next);
      },
      publish: (_, version, key) => {
        requests.push({ version, key });
        return Promise.resolve(answers.shift()!);
      },
    };
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: PublishingApi, useValue: api },
        {
          provide: MembersApi,
          useValue: {
            nameOf: (id: string) => Promise.resolve(id === 'u1' ? 'Olivia Owner' : null),
          },
        },
        { provide: MenusApi, useValue: { get: () => Promise.resolve(menuNow) } },
        {
          provide: BusinessStore,
          useFactory: () => ({ current: signal({ status }) }),
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
  });

  afterEach(() => {
    fixture?.destroy();
    vi.useRealTimers();
  });

  async function show(menu = draft(), inputs: Record<string, unknown> = {}): Promise<void> {
    fixture = TestBed.createComponent(PublishPanel);
    fixture.componentRef.setInput('menu', menu);
    fixture.componentRef.setInput('itemName', (id: string) => `Item ${id}`);
    for (const [name, value] of Object.entries(inputs)) {
      fixture.componentRef.setInput(name, value);
    }
    // What the editor does with a draft read after a publish.
    fixture.componentInstance.draftRead.subscribe((read) =>
      fixture.componentRef.setInput('menu', {
        ...fixture.componentInstance.menu(),
        hasUnpublishedChanges: read.hasUnpublishedChanges,
      }),
    );
    fixture.componentInstance.reloadRequested.subscribe(() => reloads++);
    fixture.detectChanges();
    await pass(0);
  }

  async function pass(ms: number): Promise<void> {
    await vi.advanceTimersByTimeAsync(ms);
    fixture.detectChanges();
  }

  const element = () => fixture.nativeElement as HTMLElement;
  const text = () => element().textContent!.replace(/\s+/g, ' ');
  const heading = () => element().querySelector('h2')?.textContent?.trim();
  const button = () => element().querySelector<HTMLButtonElement>('.publish-button')!;
  const currentStep = () =>
    element().querySelector('[aria-current="step"]')?.textContent?.trim() ?? null;

  async function clickPublish(): Promise<void> {
    button().click();
    await pass(0);
  }

  it('shows a menu that was never published', async () => {
    await show();
    expect(heading()).toBe('Not published yet');
    expect(button().disabled).toBe(false);
    expect(element().querySelector('.publish-track')).toBeNull();
  });

  it('shows which version guests see while newer changes wait', async () => {
    published = live(3);
    await show();
    expect(heading()).toBe('Unpublished changes');
    expect(text()).toContain('Version 3 is live.');
  });

  it('names the person who published, or only the time when the name is not available', async () => {
    published = live(3, { publishedBy: 'u1' });
    await show();
    await pass(0);
    expect(text()).toMatch(/Published Dec 19, 2026.* by \u2068Olivia Owner\u2069/);
    fixture.destroy();
    published = live(3, { publishedBy: 'u2' });
    await show();
    await pass(0);
    expect(text()).toContain('Published Dec 19, 2026');
    expect(text()).not.toContain(' by ');
  });

  it('offers a retry when the publication cannot be read', async () => {
    publicationFails = true;
    await show();
    expect(element().querySelector('[role="alert"]')).not.toBeNull();
    publicationFails = false;
    element().querySelector('button')!.click();
    await pass(0);
    expect(heading()).toBe('Not published yet');
  });

  it('follows a publish from request through committed to live', async () => {
    await show();
    answers = [{ kind: 'started', job: job('REQUESTED') }];
    jobs = [job('BUILDING'), job('COMMITTED'), job('LIVE')];

    await clickPublish();
    expect(requests.map((r) => r.version)).toEqual([5]);
    expect(heading()).toBe('Publishing');
    expect(button().disabled).toBe(true);
    expect(currentStep()).toBe('Check and build');

    await pass(1000);
    expect(text()).toContain('Checking items, prices and photos.');

    published = live(1);
    await pass(1000);
    expect(heading()).toBe('Published, updating locations');
    expect(text()).toContain('Version 1 is saved.');
    expect(currentStep()).toBe('Update locations');

    await pass(1000);
    expect(heading()).toBe('Live');
    expect(text()).toContain('Version 1 is live at 1 location.');
    expect(button().disabled).toBe(false);

    const reads = jobReads.length;
    await pass(60_000);
    expect(jobReads.length).toBe(reads); // polling stops at the end
  });

  it('does not show the old flag after a publish, and shows real newer changes once it settled', async () => {
    await show();
    answers = [{ kind: 'started', job: job('LIVE') }];
    published = live(1);
    menuNow = draft({ hasUnpublishedChanges: true });
    await clickPublish();
    expect(heading()).toBe('Live');
    await pass(10_000);
    expect(heading()).toBe('Unpublished changes');
  });

  it('corrects an old flag when the page opens right after a publish', async () => {
    published = live(1, { sourceDraftVersion: 5 });
    menuNow = draft({ hasUnpublishedChanges: true });
    await show();
    expect(heading()).toBe('Unpublished changes');
    menuNow = draft({ hasUnpublishedChanges: false });
    await pass(1500);
    expect(heading()).toBe('Live');
  });

  it('says when there was nothing new to publish', async () => {
    published = live(4);
    await show();
    answers = [{ kind: 'started', job: job('UNCHANGED') }];
    await clickPublish();
    expect(heading()).toBe('Nothing new to publish');
    expect(text()).toContain('the same as version 4');
  });

  it('lists what to fix after a failed publish, with the version that is still live', async () => {
    published = live(2);
    await show();
    const problem = (code: string, itemId: string | null) => ({
      code,
      itemId,
      message: 'API text',
      locationId: null,
    });
    answers = [
      {
        kind: 'started',
        job: job('FAILED', {
          errors: [
            problem('price_missing', 'a'),
            problem('price_missing', 'a'),
            problem('item_missing', 'b'),
          ],
        }),
      },
    ];
    await clickPublish();
    expect(heading()).toBe("This menu couldn't be published");
    expect(text()).toContain('Version 2 is still live.');
    const rows = [...element().querySelectorAll('.publish-problems li')];
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain('Item a');
    expect(rows[0].querySelector('a')!.getAttribute('href')).toBe('/catalog/a');
    expect(rows[1].querySelector('a')).toBeNull(); // the item no longer exists
    expect(text()).not.toContain('API text');
    expect(button().disabled).toBe(false);
  });

  it('repeats a request without an answer under the same key, and a new attempt under a new one', async () => {
    await show();
    answers = [{ kind: 'unknown' }, { kind: 'started', job: job('FAILED') }, { kind: 'busy' }];
    await clickPublish();
    expect(text()).toContain("We didn't get an answer.");
    await clickPublish();
    await clickPublish();
    const [first, repeated, next] = requests.map((r) => r.key);
    expect(first).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
    expect(repeated).toBe(first);
    expect(next).not.toBe(first);
  });

  it('uses a new key when the draft changed after a lost answer', async () => {
    await show();
    answers = [{ kind: 'unknown' }, { kind: 'busy' }];
    await clickPublish();
    fixture.componentRef.setInput('menu', draft({ draftVersion: 6 }));
    await clickPublish();
    expect(requests[1].version).toBe(6);
    expect(requests[1].key).not.toBe(requests[0].key);
  });

  it('asks to load the latest version on a conflict', async () => {
    await show();
    answers = [{ kind: 'conflict' }];
    await clickPublish();
    const alert = element().querySelector('.notice[role="alert"]')!;
    expect(alert.textContent).toContain('Someone else changed this menu');
    alert.querySelector('button')!.click();
    expect(reloads).toBe(1);
  });

  it('drops the previous result when a new request is refused', async () => {
    published = live(4);
    await show(draft({ hasUnpublishedChanges: false }));
    answers = [{ kind: 'started', job: job('UNCHANGED') }, { kind: 'conflict' }];
    await clickPublish();
    expect(heading()).toBe('Nothing new to publish');
    await clickPublish();
    expect(heading()).toBe('Live');
    expect(text()).toContain('Someone else changed this menu');
  });

  it('explains a refusal because of role or location access', async () => {
    await show();
    answers = [{ kind: 'forbidden' }];
    await clickPublish();
    expect(element().querySelector('.notice-error')!.textContent).toContain(
      "You can't publish this menu.",
    );
    expect(heading()).toBe('Not published yet');
  });

  it('follows the publish that is already running', async () => {
    await show();
    answers = [{ kind: 'in-progress', activeJobId: 'other' }];
    jobs = [job('BUILDING', { jobId: 'other', draftVersion: 4 })];
    await clickPublish();
    expect(jobReads).toEqual(['other']);
    expect(heading()).toBe('Publishing');
    expect(text()).toContain('An earlier publish of this menu is still running.');
  });

  it('picks up a running publish when the page opens, and stops when it closes', async () => {
    published = live(1, { activeJobId: 'j7' });
    jobs = [job('BUILDING', { jobId: 'j7' })];
    await show();
    expect(heading()).toBe('Publishing');
    const reads = jobReads.length;
    fixture.destroy();
    await vi.advanceTimersByTimeAsync(30_000);
    expect(jobReads.length).toBe(reads);
  });

  it('keeps trying without a connection and says so', async () => {
    await show();
    answers = [{ kind: 'started', job: job('REQUESTED') }];
    jobs = ['offline', 'offline', 'offline', job('LIVE')];
    await clickPublish();
    await pass(3000);
    expect(text()).toContain("We can't check the progress right now.");
    published = live(1);
    await pass(1000);
    expect(heading()).toBe('Live');
    expect(text()).not.toContain("We can't check the progress right now.");
  });

  it('says when it is slow, and allows a new publish once the version is saved', async () => {
    await show();
    answers = [{ kind: 'started', job: job('REQUESTED') }];
    jobs = [job('BUILDING')];
    await clickPublish();
    await pass(40_000);
    expect(text()).toContain('This is taking longer than usual.');
    expect(button().disabled).toBe(true);
    published = live(1);
    jobs = [job('COMMITTED')];
    await pass(5000);
    expect(button().disabled).toBe(false);
  });

  it('is off while a change is being saved and for a business that is not active', async () => {
    await show(draft(), { saving: true });
    expect(button().disabled).toBe(true);
    fixture.destroy();
    TestBed.inject(BusinessStore).current.set({ status: 'suspended' } as never);
    published = live(1);
    await show();
    expect(button().disabled).toBe(true);
    expect(text()).toContain("This business isn't active.");
  });

  it('mentions unsaved edits and a menu without locations', async () => {
    await show(draft({ locationIds: [] }), { unsavedEdits: true });
    expect(text()).toContain("edits on this page that aren't saved");
    expect(text()).toContain('No location offers this menu yet');
  });

  it('does not offer publishing for an archived menu', async () => {
    await show(draft({ status: 'archived' }));
    expect(button()).toBeNull();
  });
});
