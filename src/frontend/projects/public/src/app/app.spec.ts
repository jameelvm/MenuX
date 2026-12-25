import { TestBed } from '@angular/core/testing';
import manifestFile from '../../../../../../tests/guest-files/manifest.json';
import minimalManifest from '../../../../../../tests/guest-files/manifest-minimal.json';
import unavailableManifest from '../../../../../../tests/guest-files/manifest-unavailable.json';
import qrFile from '../../../../../../tests/guest-files/qr.json';
import conflictSnapshot from '../../../../../../tests/guest-files/snapshot-price-conflict.json';
import snapshotFile from '../../../../../../tests/guest-files/snapshot.json';
import arabic from '../../public/i18n/ar.json';
import english from '../../public/i18n/en.json';
import { App } from './app';

/** The guest page against the shared example files, which are what the backend writes (`tests/guest-files`). */
describe('Guest page', () => {
  const code = 'AAAAAAAAAAAAAAAAAAAAAA';
  const qrPath = `/data/qr/${code}.json`;
  const manifestPath = `/${qrFile.manifest}`;
  const snapshotPath = `/${manifestFile.menus[0].snapshotKey}`;
  /** Path → file content, or a status for a failing answer. A path that isn't listed answers 404. */
  let site: Record<string, unknown>;
  let requests: string[];
  let offline: boolean;

  beforeEach(() => {
    // A Monday at noon in New York: the example menu is served on Mondays, 11:00 to 15:00.
    vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-12-28T17:00Z') });
    localStorage.clear();
    offline = false;
    requests = [];
    site = {
      '/i18n/en.json': english,
      '/i18n/ar.json': arabic,
      [qrPath]: qrFile,
      [manifestPath]: manifestFile,
      [snapshotPath]: snapshotFile,
    };
    vi.stubGlobal('fetch', async (path: string) => {
      requests.push(path);
      if (offline) {
        throw new TypeError('Failed to fetch');
      }
      const file = site[path];
      return typeof file === 'number'
        ? new Response('', { status: file })
        : file === undefined
          ? new Response('', { status: 404 })
          : new Response(JSON.stringify(file));
    });
    history.replaceState(null, '', `/q/${code}`);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    history.replaceState(null, '', '/');
  });

  async function open() {
    const fixture = TestBed.createComponent(App);
    const page = fixture.nativeElement as HTMLElement;
    const settle = async () => {
      await vi.waitFor(() => {
        fixture.detectChanges();
        expect(page.querySelector('.shell')).toBeNull();
      });
    };
    await settle();
    return { page, settle };
  }

  /** Visible text, one space between elements, without the invisible direction marks around prices. */
  const text = (element: Element | null | undefined) => {
    const words: string[] = [];
    if (element) {
      const nodes = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
      while (nodes.nextNode()) {
        words.push(nodes.currentNode.textContent ?? '');
      }
    }
    return words
      .join(' ')
      .replace(/[\u2066\u2069]/g, '')
      .replace(/\s+/g, ' ')
      .trim();
  };
  const item = (page: HTMLElement, name: string) =>
    [...page.querySelectorAll('.dish')].find((i) => text(i.querySelector('h4')) === name);
  const button = (page: HTMLElement, name: string) =>
    [...page.querySelectorAll('button')].find((b) => text(b) === name)!;

  it('opens the menu behind a QR code: restaurant, sections, prices, tax and note', async () => {
    const { page } = await open();

    expect(text(page.querySelector('h1'))).toBe('Palm Court Kitchen');
    expect(text(page.querySelector('.identity'))).toBe('P Palm Court Kitchen Downtown');
    expect([...page.querySelectorAll('.section-title')].map(text)).toEqual(['Mains', 'Sides']);
    expect(text(item(page, 'Cheese burger'))).toBe(
      'Cheese burger 650 cal Vegetarian Contains: Eggs, Milk $12.50 Options and extras Sauce Ketchup',
    );
    expect(text(page.querySelector('.price-note'))).toBe(
      'Prices include tax. Prices are in US dollars.',
    );
    expect(document.title).toBe('Palm Court Kitchen');
    expect(document.documentElement.dir).toBe('ltr');
  });

  it('offers every section as a tile, in the side list and in the bar', async () => {
    const { page } = await open();
    for (const place of ['.tiles', '.side', '.chips']) {
      const names = [...page.querySelectorAll(`${place} button`)].map(text);
      expect(names).toEqual(['Mains', 'Sides']);
    }
    // The bar is only for a page that is scrolled down.
    expect(page.querySelector('.bar')!.hasAttribute('inert')).toBe(true);
  });

  it('finds dishes by name or description in any language, and says when there are none', async () => {
    const { page, settle } = await open();
    const type = async (words: string) => {
      const field = page.querySelector<HTMLInputElement>('.search input')!;
      field.value = words;
      field.dispatchEvent(new Event('input'));
      await settle();
      return [...page.querySelectorAll('.dish h4')].map(text);
    };
    expect(await type('FRI')).toEqual(['Fries']);
    expect(await type('صودا')).toEqual(['Soda']);
    expect(await type('burger cheese')).toEqual(['Cheese burger']);
    expect(await type('pizza')).toEqual([]);
    expect(text(page.querySelector('.nothing'))).toBe('No dishes match "pizza".');
    expect((await type(' ')).length).toBe(3);
  });

  it('says whether the menu is open now and when it opens next, and still shows it', async () => {
    expect(text((await open()).page.querySelector('.menu-head .hours'))).toBe(
      'Open now, until 3:00 PM',
    );
    vi.setSystemTime(new Date('2026-12-28T22:00Z'));
    const { page } = await open();
    expect(text(page.querySelector('.menu-head .hours'))).toBe(
      'Closed now Opens January 4 at 11:00 AM',
    );
    expect(page.querySelectorAll('.dish').length).toBe(3);
  });

  describe('with several menus', () => {
    const daily = (start: string, end: string) => ({
      weekly: [0, 1, 2, 3, 4, 5, 6].map((day) => ({ day, start, end })),
      dateOverrides: [],
    });
    const menu = (menuId: string, en: string, ar: string, schedule: unknown) => ({
      ...manifestFile.menus[0],
      menuId,
      name: { 'en-US': en, 'ar-AE': ar },
      schedule,
    });
    const list = (page: HTMLElement) => [...page.querySelectorAll('.menu-link')].map(text);
    const breakfast = menu('1', 'Breakfast', 'فطور', daily('07:00', '11:00'));
    const dinner = menu('2', 'Dinner', 'عشاء', daily('17:00', '22:00'));

    it('lists open menus first, each group by name', async () => {
      const all = [dinner, menu('3', 'Lunch', 'غداء', daily('11:00', '15:00')), breakfast];
      site[manifestPath] = {
        ...manifestFile,
        menus: [...all, menu('4', 'Drinks', 'مشروبات', null)],
      };
      const { page } = await open();
      expect(text(page.querySelector('.menus h2'))).toBe('Menus');
      expect(list(page)).toEqual([
        'Drinks',
        'Lunch Open now, until 3:00 PM',
        'Breakfast Closed now Opens tomorrow at 7:00 AM',
        'Dinner Closed now Opens at 5:00 PM',
      ]);
    });

    it('says "Closed now" and lists by next opening when none is open', async () => {
      site[manifestPath] = { ...manifestFile, menus: [breakfast, dinner] };
      const { page } = await open();
      expect(text(page.querySelector('.menus h2'))).toBe('Closed now');
      expect(list(page)).toEqual([
        'Dinner Opens at 5:00 PM',
        'Breakfast Opens tomorrow at 7:00 AM',
      ]);
    });
  });

  it('shows an allergen this version has no name for, rather than leaving it out', async () => {
    const file = structuredClone(snapshotFile);
    file.sections[0].items[0].allergens = ['milk', 'new_allergen'];
    site[snapshotPath] = file;
    const { page } = await open();
    expect(text(page.querySelector('.allergens'))).toBe('Contains: Milk, new allergen');
  });

  it('switches the language on the page and remembers it for the next visit', async () => {
    const { page, settle } = await open();
    const select = page.querySelector<HTMLSelectElement>('.language select')!;
    expect([...select.options].map(text)).toEqual(['English', 'العربية']);

    select.value = 'ar-AE';
    select.dispatchEvent(new Event('change'));
    await vi.waitFor(() => expect(document.documentElement.dir).toBe('rtl'));
    await settle();
    expect(text(page.querySelector('.menu-head h2'))).toBe('غداء');

    const next = (await open()).page;
    expect(text(next.querySelector('.menu-head h2'))).toBe('غداء');
  });

  it('ignores a remembered language that this restaurant does not offer', async () => {
    localStorage.setItem('menux.guest.lang', 'fr-FR');
    await open();
    expect(document.documentElement.lang).toBe('en-US');
  });

  it('reads only published files, each once (D7-3)', async () => {
    await open();
    expect(requests.sort()).toEqual(['/i18n/en.json', manifestPath, qrPath, snapshotPath].sort());
  });

  it('opens a shared /m/ link the same way', async () => {
    history.replaceState(null, '', '/m/palm-court/downtown');
    const { status: _, ...route } = qrFile;
    site['/data/routes/palm-court/downtown.json'] = route;
    const { page } = await open();
    expect(text(page.querySelector('.menu-head h2'))).toBe('Lunch');
  });

  it('shows the price of every size, and never a leftover menu price beside them (D7-8)', async () => {
    for (const snapshot of [snapshotFile, conflictSnapshot]) {
      site[snapshotPath] = snapshot;
      const { page } = await open();
      expect(text(item(page, 'Fries'))).toBe('Fries Small $3.00 Large $4.50');
    }
  });

  it('takes photos from the public copies, and leaves out one that is missing (D7-10)', async () => {
    const { page, settle } = await open();
    const folder = `/data/t/${qrFile.tenantId}/photos/01930000-0000-7000-8000-0000000000c1`;
    for (const place of ['.cover', '.dish .photo']) {
      const photo = page.querySelector<HTMLImageElement>(place)!;
      expect(photo.getAttribute('src')).toBe(`${folder}/320.webp`);
      expect(photo.getAttribute('srcset')).toBe(`${folder}/320.webp 320w, ${folder}/640.webp 640w`);
      photo.dispatchEvent(new Event('error'));
    }
    await settle();
    expect(page.querySelector('img')).toBeNull();
    expect(item(page, 'Cheese burger')).toBeDefined();
  });

  it('marks what is sold out', async () => {
    const sections = structuredClone(snapshotFile.sections);
    sections[0].items[0].soldOut = true;
    site[snapshotPath] = { ...snapshotFile, sections };
    const { page } = await open();
    expect(text(item(page, 'Cheese burger')?.querySelector('.badge'))).toBe('Sold out');
    expect(page.querySelectorAll('.badge').length).toBe(1);
  });

  it('works without the optional fields, and then says nothing about tax (D7-9, D7-14)', async () => {
    site[manifestPath] = { ...minimalManifest, somethingNew: { from: 'a later version' } };
    const { page } = await open();
    expect(text(page.querySelector('.menu-head h2'))).toBe('Lunch');
    expect(page.querySelector('.price-note')).toBeNull();

    site[manifestPath] = { ...minimalManifest, businessName: undefined, locationName: undefined };
    expect(text((await open()).page.querySelector('h1'))).toBe('Lunch');
  });

  it('says that tax is not included when the owner chose that', async () => {
    site[manifestPath] = { ...manifestFile, taxInclusive: false, priceNote: undefined };
    const { page } = await open();
    expect(text(page.querySelector('.price-note'))).toBe("Prices don't include tax.");
  });

  it('shows an Arabic restaurant right-to-left, with other text where Arabic is missing', async () => {
    site[manifestPath] = { ...manifestFile, defaultLanguage: 'ar-AE' };
    const { page } = await open();
    expect(document.documentElement.dir).toBe('rtl');
    expect(document.documentElement.lang).toBe('ar-AE');
    expect(text(page.querySelector('.menu-head h2'))).toBe('غداء');
    expect(item(page, 'صودا')).toBeDefined();
    expect(item(page, 'Fries')).toBeDefined();
    expect(text(page.querySelector('.price-note'))).toContain(arabic['price.taxIncluded']);
  });

  it.each([
    ['an unknown code', () => delete site[qrPath], english['unknown.title']],
    ['a revoked code', () => (site[qrPath] = { status: 'revoked' }), english['revoked.title']],
    [
      'an unavailable location',
      () => (site[manifestPath] = unavailableManifest),
      english['unavailable.title'],
    ],
    [
      'a location without a manifest',
      () => delete site[manifestPath],
      english['unavailable.title'],
    ],
    [
      'a location without menus',
      () => (site[manifestPath] = { ...manifestFile, menus: [] }),
      english['empty.title'],
    ],
    ['a server error', () => (site[qrPath] = 503), english['problem.title']],
    ['a refused request', () => (site[qrPath] = 403), english['problem.title']],
    ['a missing menu file', () => delete site[snapshotPath], english['problem.title']],
    [
      'a newer file version',
      () => (site[manifestPath] = { ...manifestFile, schemaVersion: 2 }),
      english['problem.title'],
    ],
  ])('explains %s', async (_, change, title) => {
    change();
    const { page } = await open();
    expect(text(page.querySelector('.notice h1, .notice h2'))).toBe(title);
    expect(page.querySelector('.dish')).toBeNull();
  });

  it('shows no names for an unavailable location', async () => {
    site[manifestPath] = unavailableManifest;
    const { page } = await open();
    expect(page.querySelector('.hero')).toBeNull();
  });

  it('asks for nothing when the address cannot be a menu', async () => {
    history.replaceState(null, '', '/q/too-short');
    const { page } = await open();
    expect(text(page.querySelector('.notice h1'))).toBe(english['unknown.title']);
    expect(requests).toEqual(['/i18n/en.json']);
  });

  it('explains a missing connection in words, and opens the menu on "Try again"', async () => {
    offline = true;
    const { page, settle } = await open();
    expect(text(page.querySelector('.notice'))).toBe(
      "The menu couldn't be loaded Check your internet connection, then try again. Try again",
    );

    offline = false;
    button(page, 'Try again').click();
    await settle();
    expect(text(page.querySelector('.menu-head h2'))).toBe('Lunch');
  });

  it('lists several menus by name, opens one, and goes back', async () => {
    const lunch = { ...manifestFile.menus[0], schedule: null };
    const breakfast = {
      ...lunch,
      menuId: 'breakfast',
      name: { 'en-US': 'Breakfast' },
      snapshotKey: 'data/breakfast.json',
    };
    site[manifestPath] = { ...manifestFile, menus: [lunch, breakfast] };
    site['/data/breakfast.json'] = { ...snapshotFile, name: breakfast.name };
    const { page, settle } = await open();
    expect([...page.querySelectorAll('.menu-link')].map(text)).toEqual(['Breakfast', 'Lunch']);

    button(page, 'Breakfast').click();
    await settle();
    expect(text(page.querySelector('.menu-head h2'))).toBe('Breakfast');
    expect(location.search).toBe('?menu=breakfast');

    button(page, 'All menus').click();
    await settle();
    expect(page.querySelectorAll('.menu-link').length).toBe(2);
    expect(location.search).toBe('');
  });

  it('has every text in both languages, with the same placeholders', () => {
    const shape = (dictionary: Record<string, string>) =>
      Object.entries(dictionary).map(([key, value]) => [key, value.match(/\{\w+\}/g) ?? []]);
    expect(shape(arabic)).toEqual(shape(english));
  });
});
