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
import { stubDialogs } from '../../shared/dialog-testing';
import { PublishPanel } from './publish-panel';

const draft = (over: Partial<MenuDraft> = {}): MenuDraft => ({
  id: 'm1',
  name: { 'en-US': 'Lunch' },
  description: {},
  status: 'draft',
  locationIds: ['l1'],
  schedule: null,
  design: null,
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
  pointerRevision: null,
  rolledBackTo: null,
  ...over,
});

const live = (publishNumber: number, over: Partial<Publication> = {}) =>
  publication({
    status: 'LIVE',
    publishNumber,
    pointerRevision: publishNumber,
    locationIds: ['l1'],
    publishedAt: '2026-12-19T10:00:00Z',
    ...over,
  });

const job = (status: PublishJobStatus, over: Partial<PublishJob> = {}): PublishJob => ({
  jobId: 'j1',
  menuId: 'm1',
  type: 'PUBLISH',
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
  let changes: (string | number)[][];
  let jobReads: string[];
  let menuNow: MenuDraft;
  let publicationFails: boolean;
  let status: string;
  let fixture: ComponentFixture<PublishPanel>;
  let reloads: number;
  let sent: number;

  beforeEach(async () => {
    stubDialogs();
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    localStorage.clear();
    published = publication();
    jobs = [];
    answers = [];
    requests = [];
    changes = [];
    jobReads = [];
    menuNow = draft({ hasUnpublishedChanges: false });
    publicationFails = false;
    status = 'active';
    reloads = 0;
    sent = 0;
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
      rollback: (_, target, revision, key) => {
        changes.push(['rollback', target, revision, key]);
        return Promise.resolve(answers.shift()!);
      },
      unpublish: (_, revision, key) => {
        changes.push(['unpublish', revision, key]);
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
    fixture.componentRef.setInput('locationName', (id: string) => `Place ${id}`);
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
    fixture.componentInstance.requestSent.subscribe(() => sent++);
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

  it('names the locations without a tax setting before it publishes, and never refuses (D7-9)', async () => {
    const taxDialog = () => element().querySelectorAll('dialog')[1];
    answers = [{ kind: 'started', job: job('LIVE') }];
    jobs = [job('LIVE')];
    await show(draft(), { untaxedLocations: ['l1', 'l2'] });
    await clickPublish();
    expect(taxDialog().open).toBe(true);
    expect(taxDialog().textContent!.replace(/[\u2068\u2069]/g, '')).toContain(
      'at Place l1 and Place l2.',
    );
    expect(requests).toEqual([]);
    taxDialog().close(); // cancelled
    await pass(0);
    expect(requests).toEqual([]);

    await clickPublish();
    taxDialog().querySelector<HTMLButtonElement>('.confirm-button')!.click();
    await pass(0);
    expect(requests.map((r) => r.version)).toEqual([5]);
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
    expect(text()).toContain('Another change to this menu is still running.');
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

  // ---------------------------------------------------------------- restore and take offline (slice 6b)

  const offlineButton = () => element().querySelector<HTMLButtonElement>('.publish-take-offline');
  const dialog = () => element().querySelector('dialog')!;

  async function confirmOffline(): Promise<void> {
    offlineButton()!.click();
    dialog().querySelector<HTMLButtonElement>('.confirm-button')!.click();
    await pass(0);
  }

  async function restore(publishNumber = 1, pointerRevision = 2): Promise<void> {
    void fixture.componentInstance.restore({ publishNumber, pointerRevision });
    await pass(0);
  }

  const unpublishJob = (status: PublishJobStatus) =>
    job(status, { type: 'UNPUBLISH', draftVersion: null });
  const rollbackJob = (status: PublishJobStatus, over: Partial<PublishJob> = {}) =>
    job(status, { type: 'ROLLBACK', draftVersion: null, ...over });

  it('offers to take offline only a live menu, also an archived one', async () => {
    await show();
    expect(offlineButton()).toBeNull();
    fixture.destroy();
    published = publication({ status: 'UNPUBLISHED', pointerRevision: 3 });
    await show();
    expect(offlineButton()).toBeNull();
    fixture.destroy();
    published = live(1);
    await show(draft({ status: 'archived' }));
    expect(offlineButton()!.disabled).toBe(false);
  });

  it('asks first, then takes the menu offline and never calls it live again', async () => {
    published = live(2, { pointerRevision: 7 });
    menuNow = draft({ hasUnpublishedChanges: false }); // the menu's flag lags behind
    await show(draft({ hasUnpublishedChanges: false }));
    offlineButton()!.click();
    await pass(0);
    expect(dialog().textContent).toContain('\u2068Place l1\u2069');
    expect(changes).toEqual([]);

    answers = [{ kind: 'started', job: unpublishJob('REQUESTED') }];
    jobs = [unpublishJob('COMMITTED'), unpublishJob('LIVE')];
    dialog().querySelector<HTMLButtonElement>('.confirm-button')!.click();
    await pass(0);
    expect(changes.map((c) => c.slice(0, 2))).toEqual([['unpublish', 7]]);
    expect(sent).toBe(1); // the editor drops its older message
    expect(offlineButton()!.textContent).toContain('Taking offline…');
    expect(offlineButton()!.querySelector('.publish-spinner')).not.toBeNull();
    expect(button().querySelector('.publish-spinner')).toBeNull();
    expect(heading()).toBe('Taking the menu offline');
    expect(button().textContent).toContain('Publish');
    expect(button().textContent).not.toContain('Publishing');
    expect(button().disabled).toBe(true);

    published = publication({ status: 'UNPUBLISHED', pointerRevision: 8 });
    await pass(1000);
    expect(heading()).toBe('Taken offline, updating locations');
    await pass(1000);
    expect(heading()).toBe('Offline');
    expect(offlineButton()).toBeNull();
    await pass(10_000);
    expect(heading()).toBe('Offline');
    expect(button().disabled).toBe(false);
  });

  it('sends the publication that was on screen when the question opened (D6-1)', async () => {
    published = live(2, { pointerRevision: 7 });
    await show();
    offlineButton()!.click();
    fixture.componentInstance.publication.set(live(3, { pointerRevision: 8 }));
    answers = [{ kind: 'publication-changed' }];
    dialog().querySelector<HTMLButtonElement>('.confirm-button')!.click();
    await pass(0);
    expect(changes[0][1]).toBe(7);
  });

  it('follows a restore and says which version is back, with the draft still to publish', async () => {
    published = live(2, { pointerRevision: 2 });
    await show(draft({ hasUnpublishedChanges: false }));
    answers = [{ kind: 'started', job: rollbackJob('REQUESTED') }];
    jobs = [rollbackJob('BUILDING'), rollbackJob('COMMITTED'), rollbackJob('LIVE')];
    await restore();
    expect(changes.map((c) => c.slice(0, 3))).toEqual([['rollback', 1, 2]]);
    expect(heading()).toBe('Restoring an earlier version');
    await pass(1000);
    expect(text()).toContain('Checking the version and its photos.');
    published = live(3, { pointerRevision: 3, rolledBackTo: 1 });
    await pass(1000);
    expect(text()).toContain('Saved as version 3.');
    menuNow = draft({ hasUnpublishedChanges: true });
    await pass(1000);
    expect(heading()).toBe('Live: restored version');
    expect(text()).toContain('Guests see version 3, restored from version 1.');
    // Going back to the draft stays possible, but the page doesn't invite to undo the restore.
    expect(button().textContent!.trim()).toBe('Publish draft');
    expect(button().disabled).toBe(false);
    expect(button().classList).not.toContain('btn-primary');
    expect(fixture.componentInstance.menu().hasUnpublishedChanges).toBe(true);
  });

  it('names the items whose photo was deleted, without sending people to the item', async () => {
    published = live(2);
    await show();
    answers = [
      {
        kind: 'started',
        job: rollbackJob('FAILED', {
          errors: [
            {
              code: 'image_unavailable',
              message: 'API text',
              itemId: 'a',
              locationId: null,
              itemName: { 'en-US': 'Old soup' },
            },
          ],
        }),
      },
    ];
    await restore();
    expect(heading()).toBe("This version couldn't be restored");
    expect(text()).toContain('Version 2 is still live.');
    const row = element().querySelector('.publish-problems li')!;
    expect(row.textContent).toContain('Old soup');
    expect(row.textContent).toContain('was deleted');
    expect(row.querySelector('a')).toBeNull();
  });

  it('says that a menu is still offline when its restore failed', async () => {
    published = publication({ status: 'UNPUBLISHED', pointerRevision: 3 });
    await show();
    answers = [{ kind: 'started', job: rollbackJob('FAILED') }];
    await restore(1, 3);
    expect(text()).toContain('The menu is still offline.');
  });

  it('loads what is live now after someone else changed it, and keeps edits on the page', async () => {
    published = live(2, { pointerRevision: 2 });
    await show();
    answers = [{ kind: 'publication-changed' }];
    await restore();
    const alert = element().querySelector('.notice[role="alert"]')!;
    expect(alert.textContent).toContain('What guests see changed');
    published = live(3, { pointerRevision: 3 });
    alert.querySelector('button')!.click();
    await pass(0);
    expect(text()).toContain('Version 3 is live at 1 location.');
    expect(element().querySelector('.notice[role="alert"]')).toBeNull();
    expect(reloads).toBe(0);
  });

  it('corrects an old flag when the page opens right after a restore', async () => {
    published = live(3, { sourceDraftVersion: 5, rolledBackTo: 1 });
    menuNow = draft({ hasUnpublishedChanges: false });
    await show(draft({ hasUnpublishedChanges: false }));
    menuNow = draft({ hasUnpublishedChanges: true });
    await pass(1500);
    expect(heading()).toBe('Live: restored version');
  });

  it('claims later edits only when the draft was edited after the restored version', async () => {
    published = live(12, { sourceDraftVersion: 5, rolledBackTo: 10 });
    await show();
    expect(text()).toContain('restored from version 10. It was made from your current draft.');
    expect(text()).not.toContain("isn't live");
    fixture.componentRef.setInput('menu', draft({ draftVersion: 6 }));
    await pass(0);
    expect(text()).toContain("Your draft has later edits that aren't live.");
  });

  it('words refusals for what was asked', async () => {
    published = live(2, { pointerRevision: 2 });
    await show();
    const expected: [PublishRequestResult, string][] = [
      [{ kind: 'forbidden' }, 'the older version is offered at locations outside your access'],
      [{ kind: 'already-live' }, 'Guests already see this version'],
      [{ kind: 'version-not-found' }, 'This version is no longer available'],
      [{ kind: 'being-archived' }, 'This menu is being archived'],
      [{ kind: 'not-live' }, 'This menu is already offline'],
      [{ kind: 'unknown' }, 'Try the same action again'],
    ];
    for (const [answer, message] of expected) {
      answers = [answer];
      await restore();
      expect(element().querySelector('.notice-error')!.textContent).toContain(message);
    }
  });

  it('repeats a lost request under the same key, but not for another action', async () => {
    published = live(2, { pointerRevision: 2 });
    await show();
    answers = [{ kind: 'unknown' }, { kind: 'unknown' }, { kind: 'unknown' }, { kind: 'busy' }];
    await restore(1, 2);
    await restore(1, 2);
    await confirmOffline();
    await restore(1, 2);
    const keys = changes.map((c) => c.at(-1));
    expect(keys[1]).toBe(keys[0]);
    expect(keys[2]).not.toBe(keys[0]);
    expect(keys[3]).not.toBe(keys[0]);
  });

  it('starts nothing while another job runs', async () => {
    published = live(2, { activeJobId: 'j7' });
    jobs = [unpublishJob('BUILDING')];
    await show();
    expect(heading()).toBe('Taking the menu offline'); // started elsewhere
    expect(offlineButton()!.disabled).toBe(true);
    await restore();
    expect(changes).toEqual([]);
  });

  it('shows its work on the button while publishing', async () => {
    await show();
    expect(button().querySelector('.publish-arrow')).not.toBeNull();
    answers = [{ kind: 'started', job: job('REQUESTED') }];
    jobs = [job('BUILDING')];
    await clickPublish();
    expect(button().querySelector('.publish-spinner')).not.toBeNull();
    expect(button().textContent).toContain('Publishing');
  });
});
