import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import en from '../../../../public/i18n/en.json';
import { I18n } from '../../core/i18n';
import { MembersApi } from '../../core/members';
import { Publication, PublishedVersion, PublishingApi, VersionPage } from '../../core/publishing';
import { stubDialogs } from '../../shared/dialog-testing';
import { RestoreRequest, VersionHistory } from './version-history';

const version = (
  publishNumber: number,
  over: Partial<PublishedVersion> = {},
): PublishedVersion => ({
  publishNumber,
  locationIds: ['l1'],
  itemCount: 12,
  publishedAt: '2026-12-19T10:00:00Z',
  publishedBy: 'u1',
  rolledBackTo: null,
  hasPriceConflict: false,
  canBeRestored: true,
  ...over,
});

const publication = (over: Partial<Publication> = {}): Publication => ({
  menuId: 'm1',
  status: 'LIVE',
  publishNumber: 3,
  sourceDraftVersion: 5,
  locationIds: ['l1'],
  publishedAt: '2026-12-19T10:00:00Z',
  publishedBy: 'u1',
  activeJobId: null,
  pointerRevision: 3,
  rolledBackTo: null,
  ...over,
});

describe('VersionHistory', () => {
  let fixture: ComponentFixture<VersionHistory>;
  let pages: Record<string, VersionPage | null>;
  let reads: (string | null)[];
  let nameRequests: string[][];
  let restores: RestoreRequest[];

  beforeEach(async () => {
    stubDialogs();
    localStorage.clear();
    reads = [];
    nameRequests = [];
    restores = [];
    pages = { first: { versions: [version(3), version(2), version(1)], nextCursor: null } };
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: PublishingApi,
          useValue: {
            versions: (_: string, cursor: string | null) => {
              reads.push(cursor);
              const page = pages[cursor ?? 'first'];
              return page ? Promise.resolve(page) : Promise.reject(new Error('down'));
            },
          },
        },
        {
          provide: MembersApi,
          useValue: {
            namesOf: (ids: string[]) => {
              nameRequests.push(ids);
              return Promise.resolve(new Map(ids.includes('u1') ? [['u1', 'Olivia Owner']] : []));
            },
          },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
  });

  async function show(inputs: Record<string, unknown> = {}): Promise<void> {
    fixture = TestBed.createComponent(VersionHistory);
    fixture.componentRef.setInput('menuId', 'm1');
    fixture.componentRef.setInput('publication', publication());
    fixture.componentRef.setInput('locationName', (id: string) => `Place ${id}`);
    for (const [name, value] of Object.entries(inputs)) {
      fixture.componentRef.setInput(name, value);
    }
    fixture.componentInstance.restore.subscribe((r) => restores.push(r));
    await settle();
  }

  async function settle(): Promise<void> {
    await fixture.whenStable();
    fixture.detectChanges();
  }

  const element = () => fixture.nativeElement as HTMLElement;
  const plain = (node: Element) =>
    node.textContent!.replace(/[\u2068\u2069]/g, '').replace(/\s+/g, ' ');
  const rows = () => [...element().querySelectorAll('.version')];
  const restoreButton = (row: Element) => row.querySelector<HTMLButtonElement>('.version-restore');
  const dialog = () => element().querySelector('dialog')!;
  const confirm = () => dialog().querySelector<HTMLButtonElement>('.confirm-button')!;

  it('lists who published what, when and where, and marks the live version', async () => {
    pages['first'] = {
      versions: [
        version(3, { rolledBackTo: 1, locationIds: ['a', 'b', 'c', 'd', 'e'] }),
        version(2, { itemCount: 1, publishedBy: 'u2', locationIds: [] }),
      ],
      nextCursor: null,
    };
    await show();
    const [live, older] = rows().map(plain);
    expect(live).toContain('Version 3');
    expect(live).toContain('Live');
    expect(live).toContain('Restored from version 1');
    expect(live).toMatch(/Published Dec 19, 2026.* by Olivia Owner/);
    expect(live).toContain('12 items');
    expect(live).toContain('Place a, Place b, Place c, and 2 more');
    expect(older).not.toContain('Live');
    expect(older).not.toContain(' by ');
    expect(older).toContain('1 item');
    expect(older).toContain('No locations');
    expect(nameRequests).toEqual([['u1', 'u2']]);
  });

  it('offers every version but the live one; all of them while the menu is offline', async () => {
    await show();
    expect(rows().map((r) => restoreButton(r) !== null)).toEqual([false, true, true]);
    fixture.destroy();
    await show({ publication: publication({ status: 'UNPUBLISHED', publishNumber: null }) });
    expect(rows().map((r) => restoreButton(r) !== null)).toEqual([true, true, true]);
  });

  it('warns about old prices and allergens before it restores (D6-5)', async () => {
    await show();
    restoreButton(rows()[2])!.click();
    await settle();
    expect(dialog().open).toBe(true);
    expect(plain(dialog())).toContain('Restore version 1?');
    expect(plain(dialog())).toContain('old prices and allergen information');
    expect(plain(dialog())).toContain('Guests will see it at Place l1');
    expect(restores).toEqual([]);
    confirm().click();
    confirm().click(); // a double click restores once
    expect(restores).toEqual([{ publishNumber: 1, pointerRevision: 3 }]);
  });

  it('says that a cleaned-up version is too old to restore (D5-5)', async () => {
    pages['first'] = {
      versions: [version(3), version(2), version(1, { canBeRestored: false })],
      nextCursor: null,
    };
    await show();
    expect(restoreButton(rows()[1])).not.toBeNull();
    expect(restoreButton(rows()[2])).toBeNull();
    expect(rows()[2].textContent).toContain('Too old to restore');
  });

  it('explains which prices guests will see when the version has a price conflict (D7-8)', async () => {
    pages['first'] = {
      versions: [version(3), version(2), version(1, { hasPriceConflict: true })],
      nextCursor: null,
    };
    await show();
    restoreButton(rows()[1])!.click();
    await settle();
    expect(dialog().querySelector('.restore-conflict')).toBeNull();
    dialog().close();
    restoreButton(rows()[2])!.click();
    await settle();
    expect(plain(dialog())).toContain(
      'Guests will see the price of each size, not the menu price.',
    );
    confirm().click(); // allowed
    expect(restores).toEqual([{ publishNumber: 1, pointerRevision: 3 }]);
  });

  it('sends the publication that was on screen when the person decided (D6-1)', async () => {
    await show();
    restoreButton(rows()[1])!.click();
    fixture.componentRef.setInput('publication', publication({ pointerRevision: 4 }));
    await settle();
    confirm().click();
    expect(restores).toEqual([{ publishNumber: 2, pointerRevision: 3 }]);
  });

  it('restores nothing when the question is cancelled', async () => {
    await show();
    restoreButton(rows()[1])!.click();
    dialog().close();
    expect(restores).toEqual([]);
  });

  it('is off while another job runs, and only shows the history of an archived menu', async () => {
    await show({ disabled: true });
    expect(restoreButton(rows()[1])!.disabled).toBe(true);
    fixture.componentRef.setInput('readOnly', true);
    await settle();
    expect(rows()).toHaveLength(3);
    expect(restoreButton(rows()[1])).toBeNull();
  });

  it('reads the list again when something else went live', async () => {
    await show();
    pages['first'] = { versions: [version(4, { rolledBackTo: 2 }), version(3)], nextCursor: null };
    fixture.componentRef.setInput(
      'publication',
      publication({ publishNumber: 4, pointerRevision: 4 }),
    );
    await settle();
    await settle();
    expect(reads).toEqual([null, null]);
    expect(plain(rows()[0])).toContain('Version 4');
  });

  it('shows older versions on request, and repeats only the part that failed', async () => {
    pages['first'] = { versions: [version(3)], nextCursor: '3' };
    pages['3'] = null;
    await show();
    element().querySelector<HTMLButtonElement>('.version-older')!.click();
    await settle();
    expect(element().querySelector('[role="alert"]')!.textContent).toContain("couldn't load");
    expect(rows()).toHaveLength(1);
    pages['3'] = { versions: [version(2), version(1)], nextCursor: null };
    element().querySelector<HTMLButtonElement>('[role="alert"] button')!.click();
    await settle();
    expect(rows().map((r) => plain(r.querySelector('h3')!))).toEqual([
      'Version 3',
      'Version 2',
      'Version 1',
    ]);
    expect(element().querySelector('.version-older')).toBeNull();
    expect(reads).toEqual([null, '3', '3']);
  });

  it('says when a menu was never published', async () => {
    pages['first'] = { versions: [], nextCursor: null };
    await show();
    expect(plain(element())).toContain("hasn't been published yet");
  });
});
