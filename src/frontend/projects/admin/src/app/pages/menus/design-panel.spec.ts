import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Component, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import en from '../../../../public/i18n/en.json';
import { I18n } from '../../core/i18n';
import { DesignChoice, MenuDraft } from '../../core/menus';
import { DesignPanel } from './design-panel';

const HERITAGE = {
  template: 'classic-heritage',
  version: 1,
  kind: 'classic',
  palettes: [
    { key: 'burgundy', colors: { background: '#fbf3e6', heading: '#6b1420' } },
    { key: 'olive', colors: { background: '#f6f3e6', heading: '#3f5224' } },
  ],
  options: [
    { key: 'palette', values: ['burgundy', 'olive'] },
    { key: 'price', values: ['plain', 'dotted'] },
  ],
  typographies: [
    { key: 'elegant-heritage', version: 1, isOwn: false },
    { key: 'heritage', version: 1, isOwn: true },
  ],
  offered: true,
};

const GARDEN = {
  ...HERITAGE,
  template: 'garden-fresh',
  kind: 'visual',
  options: [
    { key: 'photos', values: ['section', 'dishes'] },
    { key: 'ornament', values: ['leaves', 'none'] },
  ],
  typographies: [{ key: 'garden-classic', version: 1, isOwn: true }],
};

@Component({
  imports: [DesignPanel],
  template: `<adm-design-panel
    [menu]="menu()"
    [(choice)]="choice"
    [readOnly]="readOnly()"
    [changed]="true"
    (saved)="saved.set(true)"
    (undone)="choice.set(null)"
  />`,
})
class Host {
  readonly menu = signal({ id: 'm1', draftVersion: 1 } as MenuDraft);
  readonly choice = signal<DesignChoice | null>(null);
  readonly readOnly = signal(false);
  readonly saved = signal(false);
}

/** The Design tab (FR-MENU-13): what it saves, asks the server for, and sends to the preview frame. */
describe('DesignPanel', () => {
  let fixture: ComponentFixture<Host>;
  let http: HttpTestingController;
  let sent: { type: string; content: { snapshot: unknown; photos: Record<string, string> } }[];

  const settle = async () => {
    // Not whenStable(): it waits for open requests, and some tests keep one open on purpose.
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  const button = (text: string) =>
    [...fixture.nativeElement.querySelectorAll('button')].find((b: HTMLButtonElement) =>
      b.textContent!.includes(text),
    ) as HTMLButtonElement;
  const answer = async (design: string, options: string | null, body: object = {}) => {
    const request = http.expectOne(
      (r) =>
        r.url === '/api/menus/m1/preview' &&
        r.params.get('design') === design &&
        r.params.get('options') === options,
    );
    request.flush({
      tenantId: 't1',
      snapshotKey: 'k',
      manifest: {},
      snapshot: { sections: [], ...(design !== 'none' && { design: { kind: 'classic' } }) },
      problems: [],
      ...body,
    });
    await settle();
  };
  /** Opens a row under Style, unless it is open. */
  const open = async (name: string) => {
    const row = [...fixture.nativeElement.querySelectorAll('.design-row')].find((b) =>
      b.querySelector('strong').textContent.includes(name),
    );
    if (row.getAttribute('aria-expanded') === 'false') {
      row.click();
      await settle();
    }
  };
  const option = (text: string) =>
    [...fixture.nativeElement.querySelectorAll('.design-option')].find((b: HTMLButtonElement) =>
      b.textContent!.includes(text),
    ) as HTMLButtonElement;
  const frame = () => fixture.nativeElement.querySelector('iframe') as HTMLIFrameElement;
  const ready = async (source: unknown = frame().contentWindow, origin = location.origin) => {
    window.dispatchEvent(
      new MessageEvent('message', {
        data: { type: 'menux-preview-ready' },
        origin,
        source: source as Window,
      }),
    );
    await settle();
  };

  beforeEach(async () => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    const texts = TestBed.inject(I18n).init();
    http.expectOne('/i18n/en.json').flush(en);
    await texts;
    fixture = TestBed.createComponent(Host);
    fixture.detectChanges();
    sent = [];
    vi.spyOn(frame().contentWindow!, 'postMessage').mockImplementation(((message: never) =>
      sent.push(message)) as never);
    http.expectOne('/api/menus/designs').flush({ designs: [HERITAGE, GARDEN] });
    await settle();
  });

  afterEach(() => http.verify());

  it('shows a design with its defaults, then one changed option', async () => {
    await answer('none', null);
    await ready();
    expect(sent).toHaveLength(1);

    button('Classic Heritage').click();
    await settle();
    expect(fixture.componentInstance.choice()).toEqual({
      template: 'classic-heritage',
      options: { palette: 'burgundy', price: 'plain' },
      typography: 'elegant-heritage',
    });
    await answer('classic-heritage', 'palette:burgundy,price:plain');
    button('Customize style').click();
    await settle();
    await open('Colors');
    option('Olive green').click();
    await settle();
    await answer('classic-heritage', 'palette:olive,price:plain');
    expect(sent).toHaveLength(3);
    expect(option('Olive green').getAttribute('aria-pressed')).toBe('true');

    button('Templates').click();
    await settle();
    button('MenuX look').click();
    await settle();
    expect(fixture.componentInstance.choice()).toBeNull();
    await answer('none', null);
  });

  it('shows templates and settings one at a time, and filters the templates', async () => {
    await answer('none', null);
    const cards = () =>
      [...fixture.nativeElement.querySelectorAll('.design-name')].map((e: Element) =>
        e.textContent!.trim(),
      );
    expect(cards()).toEqual(['MenuX look', 'Classic Heritage', 'Garden Fresh']);
    button('With photos').click();
    await settle();
    expect(cards()).toEqual(['MenuX look', 'Garden Fresh']);
    button('Text only').click();
    await settle();
    expect(cards()).toEqual(['Classic Heritage']);

    // The standard look has no settings: the tab says so and leads back.
    button('Style').click();
    await settle();
    expect(cards()).toEqual([]);
    button('Choose a template').click();
    await settle();
    expect(cards()).toEqual(['Classic Heritage']);
  });

  it('has one slim row per setting, opens one at a time, and shows fonts in the owner’s own words', async () => {
    fixture.componentInstance.choice.set({
      template: 'classic-heritage',
      options: { palette: 'olive', price: 'plain' },
      typography: null,
    });
    await settle();
    http.expectOne((r) => r.params.get('design') === 'none');
    const preview = http.expectOne((r) => r.params.get('design') === 'classic-heritage');
    expect(preview.request.params.has('typography')).toBe(false);
    preview.flush({
      snapshot: {
        design: { kind: 'classic' },
        name: { 'en-US': 'Dinner', ar: 'العشاء' },
        sections: [
          {
            items: [
              { name: { 'en-US': 'Soup' }, price: null, image: null },
              { name: { 'en-US': 'Fish', ar: 'سمك' }, price: { amount: 1250, currency: 'USD' } },
            ],
          },
        ],
      },
      problems: [],
    });
    await settle();
    button('Style').click();
    await settle();
    const rows = [...fixture.nativeElement.querySelectorAll('.design-row')];
    expect(rows.map((r) => r.textContent.replace(/\s+/g, ' ').trim())).toEqual([
      'ColorsOlive green',
      'FontsAaHeritage', // a menu from before there was a choice has the design's own fonts
      'PricesPlain',
    ]);
    expect(option('')).toBeUndefined();

    await open('Colors');
    await open('Fonts');
    const opened = rows.filter((r) => r.getAttribute('aria-expanded') === 'true');
    expect(opened).toEqual([rows[1]]);
    const elegant = option('Elegant Heritage');
    expect(elegant.textContent).toContain('Dinner');
    expect(elegant.textContent).toContain('Fish');
    expect(elegant.textContent).toContain('$12.50');
    expect(elegant.querySelector('[dir=rtl]')!.textContent).toContain('سمك');
    expect(
      document.head.querySelector('link[href="/preview/type-elegant-heritage-1.css"]'),
    ).not.toBeNull();

    elegant.click();
    await settle();
    expect(fixture.componentInstance.choice()?.typography).toBe('elegant-heritage');
    http.expectOne((r) => r.params.get('typography') === 'elegant-heritage');
  });

  it('flips through the templates and keeps what was customized', async () => {
    const choice = () => fixture.componentInstance.choice();
    const flip = async (label: string) => {
      fixture.nativeElement.querySelector(`[aria-label="${label}"]`).click();
      await settle();
    };
    await answer('none', null);
    await flip('Next template');
    await answer('classic-heritage', 'palette:burgundy,price:plain');
    button('Style').click();
    await settle();
    await open('Colors');
    option('Olive green').click();
    await settle();
    await answer('classic-heritage', 'palette:olive,price:plain');

    await flip('Next template');
    await answer('garden-fresh', 'photos:section,ornament:leaves');
    await open('Photos');
    expect(option('Small, beside each dish')).toBeDefined(); // the settings follow the template
    await flip('Next template');
    expect(choice()).toBeNull(); // round and round
    await answer('none', null);
    await flip('Previous template');
    await answer('garden-fresh', 'photos:section,ornament:leaves');
    await flip('Previous template');
    await answer('classic-heritage', 'palette:olive,price:plain');

    button('Reset to original style').click();
    await settle();
    await answer('classic-heritage', 'palette:burgundy,price:plain');
    expect(button('Reset to original style').disabled).toBe(true);
    button('Undo').click();
    await settle();
    expect(choice()).toBeNull();
    await answer('none', null);
  });

  it('shows the top of the menu when its decoration changes, on a phone once the preview is open', async () => {
    const scrollTo = vi.spyOn(frame().contentWindow!, 'scrollTo').mockImplementation(() => {});
    let shown: Element | null = document.body;
    Object.defineProperty(frame(), 'offsetParent', { get: () => shown });
    await answer('none', null);
    button('Garden Fresh').click();
    await settle();
    await answer('garden-fresh', 'photos:section,ornament:leaves');
    button('Customize style').click();
    await settle();
    await open('Photos');
    option('Small, beside each dish').click();
    await settle();
    await answer('garden-fresh', 'photos:dishes,ornament:leaves');
    expect(scrollTo).not.toHaveBeenCalled(); // other settings leave the guest page where it is
    await open('Decoration');
    option('None').click();
    await settle();
    await answer('garden-fresh', 'photos:dishes,ornament:none');
    expect(scrollTo).toHaveBeenCalledTimes(1);

    shown = null;
    option('Leaves').click();
    await settle();
    await answer('garden-fresh', 'photos:dishes,ornament:leaves');
    expect(scrollTo).toHaveBeenCalledTimes(1);
    shown = document.body;
    [...fixture.nativeElement.querySelectorAll('.design-foot button')]
      .find((b: HTMLButtonElement) => b.textContent!.trim() === 'Preview')
      .click();
    await settle();
    expect(scrollTo).toHaveBeenCalledTimes(2);
  });

  it('waits for the frame, and answers no other window or host', async () => {
    await answer('none', null);
    await ready(window);
    await ready(frame().contentWindow, 'https://elsewhere.example');
    expect(sent).toHaveLength(0);
    await ready();
    expect(sent.map((m) => m.type)).toEqual(['menux-preview']);
  });

  it('a late answer to an earlier choice is dropped', async () => {
    const early = http.expectOne((r) => r.params.get('design') === 'none');
    await ready();
    button('Classic Heritage').click();
    await settle();
    await answer('classic-heritage', 'palette:burgundy,price:plain');
    early.flush({ snapshot: { sections: [] }, problems: [] });
    await settle();
    expect(sent).toHaveLength(1);
  });

  it('gives the frame private photo addresses for a look with photos', async () => {
    const item = { image: { assetId: 'a1' } };
    await ready();
    await answer('none', null, { snapshot: { sections: [{ items: [item, item] }] } });
    http.expectOne('/api/media/a1').flush({
      id: 'a1',
      status: 'ready',
      renditions: [
        { width: 400, height: 300, url: 'https://private.example/400' },
        { width: 1200, height: 900, url: null },
      ],
    });
    await settle();
    expect(sent[0].content.photos).toEqual({ 'a1/400': 'https://private.example/400' });
  });

  it('names what would block publishing, and offers another try after a failure', async () => {
    await answer('none', null, {
      problems: [{ code: 'price_conflict', message: '', itemName: 'Soup' }],
    });
    expect(fixture.nativeElement.querySelector('.design-problems').textContent).toContain('Soup');

    button('Classic Heritage').click();
    await settle();
    http
      .expectOne((r) => r.params.get('design') === 'classic-heritage')
      .flush(null, { status: 503, statusText: 'busy' });
    await settle();
    expect(fixture.nativeElement.querySelector('[role=alert]')).not.toBeNull();
  });

  it('saves on request, and is only a preview for people who may not edit', async () => {
    await answer('none', null);
    button('Save').click();
    expect(fixture.componentInstance.saved()).toBe(true);
    fixture.componentInstance.readOnly.set(true);
    await settle();
    expect(button('Save')).toBeUndefined();
    expect(button('Classic Heritage').disabled).toBe(true);
    expect(fixture.nativeElement.querySelector('[aria-label="Next template"]')).toBeNull();
  });

  it('shows a withdrawn design only for a menu that is saved with it', async () => {
    await answer('none', null);
    const cards = () => fixture.nativeElement.querySelectorAll('.design-card').length;
    const again = async (design: object | null) => {
      fixture.destroy();
      fixture = TestBed.createComponent(Host);
      fixture.componentInstance.menu.set({ id: 'm1', draftVersion: 1, design } as MenuDraft);
      fixture.detectChanges();
      http
        .expectOne('/api/menus/designs')
        .flush({ designs: [HERITAGE, { ...GARDEN, offered: false }] });
      await settle();
      await answer('none', null);
    };

    await again(null);
    expect(cards()).toBe(2);
    expect(button('Garden Fresh')).toBeUndefined();

    await again({ template: 'garden-fresh' });
    expect(cards()).toBe(3);
    expect(button('Garden Fresh').textContent).toContain('No longer offered');
    expect(button('Classic Heritage').textContent).not.toContain('No longer offered');
  });
});
