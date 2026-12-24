import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../../public/i18n/en.json';
import { CatalogApi } from '../../core/catalog';
import { I18n } from '../../core/i18n';
import { ItemPlacement, MenusApi } from '../../core/menus';
import { stubDialogs } from '../../shared/dialog-testing';
import { ItemEditor } from './item-editor';

const money = (amount: number) => ({ amount, currency: 'USD' });
const item = (sizes: number[], version = 3) => ({
  id: 'i1',
  name: { 'en-US': 'Soup' },
  description: {},
  price: sizes.length ? null : money(700),
  calories: null,
  variants: sizes.map((amount, i) => ({
    id: `v${i}`,
    name: { 'en-US': `Size ${i}` },
    price: money(amount),
    calories: null,
  })),
  modifierGroupIds: [],
  allergens: [],
  dietary: [],
  imageAssetId: null,
  status: 'active',
  version,
});
const on = (menuId: string, price: number | null, more: Partial<ItemPlacement> = {}) =>
  ({
    menuId,
    menuName: { 'en-US': `Menu ${menuId}` },
    menuStatus: 'draft',
    sectionId: 's1',
    sectionName: { 'en-US': 'Soups' },
    priceOverride: price === null ? null : money(price),
    hidden: false,
    soldOut: false,
    ...more,
  }) as ItemPlacement;

/** Saving sizes on an item that has a menu price shows it as going away and removes it (D7-8). */
describe('ItemEditor menu prices', () => {
  let fixture: ComponentFixture<ItemEditor>;
  let placements: ItemPlacement[];
  let calls: unknown[][];
  let saveResult: string;
  let updateResults: Record<string, string>;
  let failPlacements: boolean;

  beforeEach(async () => {
    stubDialogs();
    localStorage.clear();
    calls = [];
    saveResult = 'saved';
    updateResults = {};
    failPlacements = false;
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
                allergenScheme: { key: 'us-fda-9', codes: [] },
                dietaryCodes: [],
                halalStatuses: [],
                toVerify: [],
              }),
            listGroups: () => Promise.resolve([]),
            getItem: () => Promise.resolve(current),
            updateItem: (_: string, request: { variants: { price: unknown }[] }) => {
              calls.push(['item', request.variants.length]);
              return Promise.resolve(
                saveResult === 'saved'
                  ? {
                      kind: 'saved',
                      value: item(
                        request.variants.map(() => 700),
                        4,
                      ),
                    }
                  : { kind: saveResult },
              );
            },
          },
        },
        {
          provide: MenusApi,
          useValue: {
            placementsOf: () =>
              failPlacements ? Promise.reject(new Error('offline')) : Promise.resolve(placements),
            get: (id: string) =>
              Promise.resolve({
                id,
                draftVersion: 9,
                sections: placements
                  .filter((p) => p.menuId === id)
                  .map((p) => ({ id: p.sectionId, items: [{ ...p, itemId: 'i1' }] })),
              }),
            updateItem: (...args: unknown[]) => {
              calls.push(['menu', ...args]);
              const kind = updateResults[args[0] as string] ?? 'saved';
              if (kind === 'saved') {
                placements = placements.map((p) =>
                  p.menuId === args[0] ? { ...p, priceOverride: null } : p,
                );
              }
              return Promise.resolve({ kind });
            },
          },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
  });

  let current: ReturnType<typeof item>;

  async function show(sizes: number[], ...where: ItemPlacement[]): Promise<void> {
    current = item(sizes);
    placements = where;
    fixture = TestBed.createComponent(ItemEditor);
    fixture.componentRef.setInput('itemId', 'i1');
    await settle();
  }

  async function settle(): Promise<void> {
    for (let i = 0; i < 4; i++) {
      fixture.detectChanges();
      await fixture.whenStable();
      await new Promise((done) => setTimeout(done));
    }
    fixture.detectChanges();
  }

  const element = () => fixture.nativeElement as HTMLElement;
  const box = () => element().querySelector('.price-removal');
  const dialog = () => element().querySelector<HTMLDialogElement>('adm-confirm-dialog dialog')!;
  const click = async (button: HTMLButtonElement) => {
    button.click();
    await settle();
  };
  const save = () => click(element().querySelector('.page-header button[type="submit"]')!);
  const confirm = () => click(dialog().querySelector('.confirm-button')!);
  const plain = (node: Element | null) => (node?.textContent ?? '').replace(/[\u2066-\u2069]/g, '');
  const notice = () => plain(element().querySelector('.editor-notice'));
  const removal = (menu: string, hidden = false) => [
    'menu',
    menu,
    's1',
    'i1',
    { priceOverride: null, hidden },
    9,
  ];

  it('shows the menu price in the red box once sizes are added; Save asks, then removes it', async () => {
    await show([], on('a', 800, { hidden: true }), on('b', null));
    expect(box()).toBeNull();
    const add = [...element().querySelectorAll('button')].find((b) =>
      b.textContent!.includes('Add size'),
    )!;
    await click(add);
    const form = (
      fixture.componentInstance as unknown as {
        form: { variants: { name: Record<string, string>; price: string }[] };
      }
    ).form;
    expect(form.variants[0].price).toBe('7.00');
    form.variants[0].name['en-US'] = 'Small';
    form.variants[1].name['en-US'] = 'Large';
    form.variants[1].price = '10.00';

    expect(plain(box())).toContain('Menu a');
    expect(plain(box())).toContain('$8.00');
    expect(plain(box())).toContain('will be removed when you save');
    expect(plain(box())).not.toContain('Menu b');
    expect(calls).toEqual([]);

    await save();
    expect(dialog().open).toBe(true);
    expect(plain(dialog())).toContain('Menu a: $8.00');
    expect(plain(dialog())).not.toContain('Menu b');
    expect(calls).toEqual([]);

    await confirm();
    expect(box()).toBeNull();
    expect(calls).toEqual([['item', 2], removal('a', true)]);
    expect(notice()).toContain('The menu price was removed');
    expect(plain(element().querySelector('adm-item-placements'))).not.toContain('Price conflict');
  });

  it('hides the box again when the sizes are removed, and keeps the menu price', async () => {
    await show([700, 1000], on('a', 800));
    expect(box()).not.toBeNull();
    await click(element().querySelector('.size-remove')!);
    expect(box()).toBeNull();
    await save();
    expect(calls).toEqual([['item', 0]]);
  });

  it('saves nothing when the owner cancels', async () => {
    await show([700, 1000], on('a', 800));
    await save();
    dialog().close();
    await settle();
    expect(calls).toEqual([]);
    expect(box()).not.toBeNull();
  });

  it('keeps the menu price when the item could not be saved', async () => {
    await show([700, 1000], on('a', 800));
    saveResult = 'conflict';
    await save();
    await confirm();
    expect(calls).toEqual([['item', 2]]);
  });

  it('names the menus whose price is still there', async () => {
    await show([700, 1000], on('a', 800), on('b', 900));
    updateResults['a'] = 'forbidden';
    await save();
    await confirm();
    expect(calls).toEqual([['item', 2], removal('a'), removal('b')]);
    expect(notice()).toContain('still on: Menu a.');
  });

  it('leaves a price that changed after it was shown, and shows the new one', async () => {
    await show([700, 1000], on('a', 800));
    placements = [on('a', 950)];
    await save();
    await confirm();
    expect(calls).toEqual([['item', 2]]);
    expect(notice()).toContain('still on: Menu a.');
    expect(plain(box())).toContain('$9.50');
  });

  it('shows no box when no active menu has a price, or the item has no sizes', async () => {
    await show([700, 1000], on('a', null), on('b', 800, { menuStatus: 'archived' }));
    await save();
    expect(box()).toBeNull();
    expect(dialog().open).toBe(false);
    expect(calls).toEqual([['item', 2]]);

    calls = [];
    await show([], on('a', 800));
    await save();
    expect(calls).toEqual([['item', 0]]);
  });

  it('removes no price that it could not show', async () => {
    failPlacements = true;
    await show([700, 1000], on('a', 800));
    expect(box()).toBeNull();
    failPlacements = false;
    await save();
    expect(calls).toEqual([['item', 2]]);
    expect(plain(box())).toContain('$8.00'); // now shown, so the next save removes it
  });
});
