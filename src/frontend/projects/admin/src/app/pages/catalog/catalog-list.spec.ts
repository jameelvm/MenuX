import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { CatalogApi, CatalogItem, CatalogStatus, ItemPage } from '../../core/catalog';
import { MediaApi } from '../../core/media';
import { CatalogList } from './catalog-list';

interface Call {
  status: CatalogStatus;
  cursor: string | null;
  limit: number;
  query: string;
  resolve: (page: ItemPage) => void;
}

function item(name: string): CatalogItem {
  return {
    id: name,
    name: { 'en-US': name },
    description: {},
    price: null,
    variants: [],
    modifierGroupIds: [],
    allergens: [],
    dietary: [],
    containsPork: null,
    containsAlcohol: null,
    halalStatus: null,
    calories: null,
    imageAssetId: null,
    status: 'active',
    version: 1,
  } as unknown as CatalogItem;
}

const page = (names: string[], nextCursor: string | null = null): ItemPage => ({
  items: names.map(item),
  nextCursor,
});

describe('CatalogList search (server-side, doc 07 C9)', () => {
  let calls: Call[];

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    calls = [];
    const catalog: Partial<CatalogApi> = {
      settings: () =>
        Promise.resolve({
          defaultLanguage: 'en-US',
          currency: 'USD',
          currencyMinorUnits: 2,
        } as Awaited<ReturnType<CatalogApi['settings']>>),
      listItems: (status, cursor, limit = 50, query = '') =>
        new Promise<ItemPage>((resolve) => calls.push({ status, cursor, limit, query, resolve })),
    };
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: CatalogApi, useValue: catalog },
        { provide: MediaApi, useValue: { get: () => Promise.resolve('missing') } },
      ],
    });
  });

  afterEach(() => {
    vi.useRealTimers();
    TestBed.inject(HttpTestingController).match(() => true); // dictionary loads aren't under test
  });

  async function setup() {
    const fixture = TestBed.createComponent(CatalogList);
    const settle = async () => {
      for (let i = 0; i < 10; i++) {
        await Promise.resolve();
      }
      fixture.detectChanges();
    };
    await settle();
    calls[0].resolve(page(['Burger', 'Fries'], 'list-cursor'));
    await settle();
    const element = fixture.nativeElement as HTMLElement;
    const input = element.querySelector('#search') as HTMLInputElement;
    const type = async (text: string) => {
      input.value = text;
      input.dispatchEvent(new Event('input', { bubbles: true }));
      await settle();
    };
    const names = () =>
      [...element.querySelectorAll('.item-name')].map((n) => n.textContent?.trim());
    const text = () => element.textContent ?? '';
    const button = () => element.querySelector('.load-more button') as HTMLButtonElement | null;
    return { fixture, element, settle, type, names, text, button };
  }

  it('asks the API ~300 ms after typing stops, from the first page, 50 per page', async () => {
    const { type, settle } = await setup();
    expect(calls.map((c) => [c.status, c.cursor, c.limit, c.query])).toEqual([
      ['active', null, 50, ''],
    ]);
    await type('b');
    await type('bu');
    await type('burger ');
    vi.advanceTimersByTime(299);
    await settle();
    expect(calls).toHaveLength(1);
    vi.advanceTimersByTime(1);
    await settle();
    expect(calls).toHaveLength(2);
    expect(calls[1]).toMatchObject({ status: 'active', cursor: null, limit: 50, query: 'burger' });
  });

  it('never lets an older response overwrite newer results', async () => {
    const { type, settle, names } = await setup();
    await type('fri');
    vi.advanceTimersByTime(300);
    await type('bur');
    vi.advanceTimersByTime(300);
    await settle();
    const [, older, newer] = calls;
    expect([older.query, newer.query]).toEqual(['fri', 'bur']);

    newer.resolve(page(['Burger', 'Cheeseburger']));
    await settle();
    older.resolve(page(['Fries']));
    await settle();
    expect(names()).toEqual(['Burger', 'Cheeseburger']);
  });

  it('tells "more to search" apart from "no matches" at the end of the catalog', async () => {
    const { type, settle, text, button } = await setup();
    await type('pizza');
    vi.advanceTimersByTime(300);
    await settle();

    // The cap was reached without matches: a cursor came back.
    calls[1].resolve(page([], 'search-cursor'));
    await settle();
    expect(text()).toContain('catalog.searchPartial');
    expect(text()).not.toContain('catalog.noMatch');
    expect(button()?.textContent).toContain('catalog.searchMore');

    button()!.click();
    await settle();
    expect(calls[2]).toMatchObject({ cursor: 'search-cursor', query: 'pizza', status: 'active' });

    calls[2].resolve(page([]));
    await settle();
    expect(text()).toContain('catalog.noMatch');
    expect(text()).not.toContain('catalog.searchPartial');
    expect(button()).toBeNull();
  });

  it('appends further pages of matches and resets paging when the search or status changes', async () => {
    const { fixture, type, settle, names, button, element } = await setup();
    await type('burger');
    vi.advanceTimersByTime(300);
    await settle();
    calls[1].resolve(page(['Burger', 'Cheeseburger'], 'c1'));
    await settle();
    expect(button()?.textContent).toContain('catalog.loadMore');
    button()!.click();
    await settle();
    expect(calls[2]).toMatchObject({ cursor: 'c1', query: 'burger' });
    calls[2].resolve(page(['Veggie burger']));
    await settle();
    expect(names()).toEqual(['Burger', 'Cheeseburger', 'Veggie burger']);

    // Status change: first page of the archived list, same search.
    const archived = element.querySelectorAll('.segmented button')[1] as HTMLButtonElement;
    archived.click();
    await settle();
    expect(calls[3]).toMatchObject({ status: 'archived', cursor: null, query: 'burger' });
    calls[3].resolve(page(['Old burger']));
    await settle();
    expect(names()).toEqual(['Old burger']);

    // Clearing the search lists the plain catalog again, from the first page.
    await type('');
    vi.advanceTimersByTime(300);
    await settle();
    expect(calls[4]).toMatchObject({ status: 'archived', cursor: null, query: '' });
    fixture.destroy();
  });

  it('does not search again when only spaces change', async () => {
    const { type, settle } = await setup();
    await type('burger');
    vi.advanceTimersByTime(300);
    await settle();
    await type('burger  ');
    vi.advanceTimersByTime(300);
    await settle();
    expect(calls).toHaveLength(2);
  });
});
