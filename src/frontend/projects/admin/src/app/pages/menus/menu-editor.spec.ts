import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../../public/i18n/en.json';
import { Access } from '../../core/access';
import { BusinessStore } from '../../core/business';
import { CatalogApi } from '../../core/catalog';
import { I18n } from '../../core/i18n';
import { MembersApi } from '../../core/members';
import { MenusApi, Placement } from '../../core/menus';
import { PublishingApi } from '../../core/publishing';
import { stubDialogs } from '../../shared/dialog-testing';
import { MenuEditor } from './menu-editor';

const money = (amount: number) => ({ amount, currency: 'USD' });
const catalogItem = (id: string, sizes: number[]) => ({
  id,
  name: { 'en-US': `Item ${id}` },
  description: {},
  price: sizes.length ? null : money(900),
  variants: sizes.map((amount, i) => ({
    id: `${id}-${i}`,
    name: { 'en-US': `Size ${i}` },
    price: money(amount),
    calories: null,
  })),
  modifierGroupIds: [],
  allergens: [],
  dietary: [],
  imageAssetId: null,
  status: 'active',
  version: 1,
});
const place = (itemId: string, override: number | null, hidden = false): Placement => ({
  itemId,
  priceOverride: override === null ? null : money(override),
  hidden,
  soldOut: false,
});
const location = (id: string, taxInclusive: boolean | null, status = 'active') => ({
  id,
  name: `Place ${id}`,
  status,
  priceDisplay: { taxInclusive, priceNote: null },
});

/** Price conflicts (D7-8) and locations without a tax setting (D7-9) in the menu editor. */
describe('MenuEditor prices', () => {
  let fixture: ComponentFixture<MenuEditor>;
  let placements: Placement[];
  let updates: unknown[][];

  const draft = () => ({
    id: 'm1',
    name: { 'en-US': 'Lunch' },
    description: {},
    status: 'draft',
    locationIds: ['l1', 'l2', 'l3'],
    schedule: null,
    design: null,
    hasUnpublishedChanges: true,
    draftVersion: 5,
    sections: [
      { id: 's1', name: { 'en-US': 'Mains' }, description: {}, hidden: false, items: placements },
    ],
    updatedAt: '2026-12-23T10:00:00Z',
  });

  beforeEach(async () => {
    stubDialogs();
    localStorage.clear();
    updates = [];
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: CatalogApi,
          useValue: {
            settings: () =>
              Promise.resolve({
                defaultLanguage: 'en-US',
                supportedLanguages: ['en-US'],
                currency: 'USD',
                currencyMinorUnits: 2,
              }),
            listItems: (status: string) =>
              Promise.resolve({
                items:
                  status === 'active'
                    ? [catalogItem('a', [500, 800]), catalogItem('b', [600]), catalogItem('c', [])]
                    : [],
                nextCursor: null,
              }),
          },
        },
        {
          provide: MenusApi,
          useValue: {
            get: () => Promise.resolve(draft()),
            locations: () =>
              Promise.resolve([
                location('l1', null),
                location('l2', true),
                location('l3', null, 'inactive'),
                location('l4', null),
              ]),
            setSoldOut: (...args: unknown[]) => {
              updates.push(args);
              return Promise.resolve({ kind: 'saved', value: draft() });
            },
            updateItem: (...args: unknown[]) => {
              updates.push(args);
              placements = placements.map((p) =>
                p.itemId === args[2] ? { ...p, priceOverride: null } : p,
              );
              return Promise.resolve({ kind: 'saved', value: draft() });
            },
          },
        },
        {
          provide: PublishingApi,
          useValue: {
            publication: () =>
              Promise.resolve({ menuId: 'm1', status: 'NOT_PUBLISHED', locationIds: [] }),
          },
        },
        { provide: MembersApi, useValue: { nameOf: () => Promise.resolve(null) } },
        {
          provide: BusinessStore,
          useValue: { current: signal({ status: 'active', defaultLanguage: 'en-US' }) },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
  });

  async function show(...items: Placement[]): Promise<void> {
    placements = items;
    fixture = TestBed.createComponent(MenuEditor);
    fixture.componentRef.setInput('menuId', 'm1');
    await settle();
  }

  async function settle(): Promise<void> {
    for (let i = 0; i < 3; i++) {
      await fixture.whenStable();
      fixture.detectChanges();
    }
  }

  const element = () => fixture.nativeElement as HTMLElement;
  const rows = () => [...element().querySelectorAll('.placement-row')];
  const openSettings = async (index: number) => {
    rows()[index].querySelector<HTMLButtonElement>('[aria-expanded]')!.click();
    await settle();
  };

  it('marks every conflict, hidden items too, and counts them', async () => {
    await show(place('a', 700), place('b', 700, true), place('c', 700));
    expect(rows().map((r) => r.querySelector('.price-conflict') !== null)).toEqual([
      true,
      true,
      false,
    ]);
    expect(element().querySelector('.price-conflicts')!.textContent).toContain('2 items');
  });

  it('resolves a conflict by removing the menu price and keeps the item hidden', async () => {
    await show(place('b', 700, true));
    await openSettings(0);
    expect(element().querySelector('[id^="override-"]')).toBeNull(); // no other price can be typed
    expect(element().textContent).toContain('$7.00');
    element().querySelector<HTMLButtonElement>('.remove-menu-price')!.click();
    await settle();
    expect(updates).toEqual([['m1', 's1', 'b', { priceOverride: null, hidden: true }, 5]]);
    expect(element().querySelector('.price-conflict, .price-conflicts')).toBeNull();
  });

  it('offers a menu price only for items without sizes', async () => {
    await show(place('a', null), place('c', null));
    await openSettings(0);
    expect(element().querySelector('[id^="override-"]')).toBeNull();
    expect(element().textContent).toContain('Each size has its own price');
    await openSettings(1);
    expect(element().querySelector('[id^="override-"]')).not.toBeNull();
  });

  const as = (permissions: string[], ...ids: string[]) =>
    TestBed.inject(Access).info.set({
      roles: [],
      permissions,
      locations: ids.map((id) => ({ id, name: id })),
    });

  it('lets an editor edit but not publish', async () => {
    as(['menu.edit', 'item.sold_out']);
    await show(place('c', null));
    expect(rows()[0].querySelector('[aria-expanded]')).not.toBeNull();
    expect(element().querySelector('.publish-button')).toBeNull();
    expect(element().textContent).toContain("don't let you publish this menu");
  });

  it('lets location staff only mark items as sold out', async () => {
    as(['item.sold_out'], 'l1', 'l2', 'l3');
    await show(place('c', null));
    expect(rows()[0].querySelector('button')).toBeNull();
    expect(element().textContent).toContain('You can mark items as sold out.');
    rows()[0].querySelector<HTMLInputElement>('.sold-out-check input')!.click();
    await settle();
    expect(updates).toEqual([['m1', 's1', 'c', true, 5]]);
  });

  it('is only shown to someone of other locations', async () => {
    as(['menu.edit', 'menu.publish', 'item.sold_out'], 'l1');
    await show(place('c', null));
    expect(rows()[0].querySelector('button, input')).toBeNull();
    expect(element().querySelector('.publish-button')).toBeNull();
    expect(element().textContent).toContain('You can look at this');
  });

  it('tells the publish panel which active locations of this menu have no tax setting', async () => {
    await show(place('c', null));
    element().querySelector<HTMLButtonElement>('.publish-button')!.click();
    await settle();
    const dialog = [...element().querySelectorAll('dialog')].find((d) => d.open)!;
    const text = dialog.textContent!.replace(/[\u2068\u2069]/g, '');
    expect(text).toContain('at Place l1.');
  });
});
