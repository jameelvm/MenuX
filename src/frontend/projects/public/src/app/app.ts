import { DOCUMENT, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { Look } from './design';
import {
  GuestFiles,
  Manifest,
  MenuEntry,
  RouteFile,
  SCHEMA_VERSION,
  Snapshot,
} from './guest-files';
import { MenuView } from './menu-view';
import { Hours, hoursAt } from './schedule';
import { Texts } from './texts';

/** Pages without a menu; each has a title and a text in the dictionaries. */
export type Notice = 'unknown' | 'revoked' | 'unavailable' | 'empty' | 'problem';

interface Place {
  readonly tenantId: string;
  readonly manifest: Manifest;
  readonly menus: readonly MenuEntry[];
}

interface ListedMenu {
  readonly menuId: string;
  readonly name: string;
  readonly hours: Hours | null;
}

/**
 * The guest page behind `/q/{code}` and `/m/{business}/{location}` (slice 7c): address → routing file → the location's
 * manifest → the menu's snapshot. Which menu is open is kept in `?menu=`, so the phone's back button works. There are
 * only these two addresses, so no router is loaded.
 */
@Component({
  selector: 'pub-root',
  imports: [MenuView],
  templateUrl: './app.html',
  host: { '(window:popstate)': 'showFromAddress()' },
})
export class App {
  protected readonly texts = inject(Texts);
  private readonly files = inject(GuestFiles);
  protected readonly look = inject(Look);
  private readonly document = inject(DOCUMENT);
  private readonly window = this.document.defaultView!;

  protected readonly notice = signal<Notice | null>(null);
  protected readonly loading = signal(true);
  protected readonly place = signal<Place | null>(null);
  protected readonly menu = signal<Snapshot | null>(null);

  protected readonly taxText = computed(() => {
    const included = this.place()?.manifest.taxInclusive;
    return included === true
      ? 'price.taxIncluded'
      : included === false
        ? 'price.taxNotIncluded'
        : null;
  });

  /** The time, once a minute, so a page left on the table follows the opening hours. */
  private readonly now = signal(new Date());

  /**
   * Menus that are open now first, then the closed ones, each group by name as shown; if none is open, by their next
   * opening, menus without one last (D7-7).
   */
  protected readonly menus = computed<readonly ListedMenu[]>(() => {
    const place = this.place();
    const listed = (place?.menus ?? []).map((entry, index) => ({
      menuId: entry.menuId,
      name: this.texts.of(entry.name) || this.texts.t('menus.unnamed', { number: index + 1 }),
      hours: hoursAt(entry.schedule, place?.manifest.timeZone, this.now()),
    }));
    const byName = (a: ListedMenu, b: ListedMenu) =>
      a.name.localeCompare(b.name, this.texts.language());
    const closed = (menu: ListedMenu) => (menu.hours?.open === false ? 1 : 0);
    const next = (menu: ListedMenu) => menu.hours?.next ?? Number.MAX_SAFE_INTEGER;
    return listed.every(closed)
      ? listed.sort((a, b) => next(a) - next(b) || byName(a, b))
      : listed.sort((a, b) => closed(a) - closed(b) || byName(a, b));
  });
  protected readonly allClosed = computed(() =>
    this.menus().every((menu) => menu.hours?.open === false),
  );
  protected readonly hours = computed(
    () => this.menus().find((menu) => menu.menuId === this.menu()?.menuId)?.hours ?? null,
  );

  /**
   * The first dish photo of the open menu fills the top of the page: owners decide the order of their dishes. Where the
   * first dish has a large photo of its own, the next photo is taken if there is one.
   */
  protected readonly cover = computed(() => {
    const place = this.place();
    const photos = this.menu()?.sections.flatMap((s) => s.items.map((i) => i.image)) ?? [];
    if (!place || !this.look.photoInHeader()) {
      return null;
    }
    const usable = (from: typeof photos) => from.find((p) => p?.renditions.length);
    const large = this.look.photos() === 'cards' || this.look.photos() === 'mixed';
    const next = large ? usable(photos.slice(1)) : null;
    return this.files.photo(place.tenantId, next ?? usable(photos) ?? null);
  });
  protected readonly coverMissing = signal<string | null>(null);

  protected readonly business = computed(
    () => this.place()?.manifest.businessName || this.texts.of(this.menu()?.name),
  );
  /** Stands where a logo will be once restaurants can have one (FR-QR-09, phase 2). */
  protected readonly initial = computed(() => [...this.business().trim()][0] ?? '');

  /** Only the newest request may change the page: a slow answer to an earlier tap is dropped. */
  private request = 0;

  constructor() {
    const timer = setInterval(() => this.now.set(new Date()), 60_000);
    inject(DestroyRef).onDestroy(() => clearInterval(timer));
    void this.load();
  }

  protected async load(fresh = false): Promise<void> {
    const request = this.start();
    this.place.set(null);
    try {
      const found = await this.locate(fresh);
      if (typeof found !== 'string') {
        this.texts.start(found.manifest.languages ?? [], found.manifest.defaultLanguage);
      }
      // The menu's file is read at the same time as the page's own words.
      const words = this.texts.load();
      const entry = typeof found === 'string' ? null : this.chosen(found);
      const [menu] = await Promise.all([entry ? this.snapshot(entry, fresh) : null, words]);
      if (request !== this.request) {
        return;
      }
      if (typeof found === 'string') {
        this.finish(found);
        return;
      }
      if (!this.texts.loaded) {
        this.finish('problem');
        return;
      }
      await this.look.use(menu?.design);
      if (request !== this.request) {
        return;
      }
      this.place.set(found);
      this.document.title = found.manifest.businessName ?? this.texts.t('menus.title');
      this.menu.set(menu);
      this.finish(found.menus.length ? null : 'empty');
    } catch {
      await this.fail(request);
    }
  }

  protected async showFromAddress(): Promise<void> {
    const place = this.place();
    if (!place) {
      return;
    }
    const request = this.start();
    const entry = this.chosen(place);
    try {
      const menu = entry && (await this.snapshot(entry, false));
      await this.look.use(menu?.design);
      if (request === this.request) {
        this.menu.set(menu);
        this.finish(place.menus.length ? null : 'empty');
        this.window.scrollTo(0, 0);
      }
    } catch {
      await this.fail(request);
    }
  }

  protected show(menuId: string | null): void {
    const url = new URL(this.window.location.href);
    if (menuId) {
      url.searchParams.set('menu', menuId);
    } else {
      url.searchParams.delete('menu');
    }
    this.window.history.pushState(null, '', url);
    void this.showFromAddress();
  }

  protected chooseLanguage(event: Event): void {
    void this.texts.choose((event.target as HTMLSelectElement).value);
  }

  private async locate(fresh: boolean): Promise<Place | Notice> {
    const key = this.files.entry();
    const route = key && (await this.files.read<RouteFile>(key, fresh));
    if (!route) {
      return 'unknown';
    }
    if (route.status === 'revoked') {
      return 'revoked';
    }
    if (!route.manifest || !route.tenantId) {
      throw new Error('The routing file is incomplete.');
    }
    const manifest = await this.files.read<Manifest>(route.manifest, fresh);
    if (!manifest) {
      return 'unavailable';
    }
    checkVersion(manifest);
    return manifest.status === 'available'
      ? { tenantId: route.tenantId, manifest, menus: manifest.menus ?? [] }
      : 'unavailable';
  }

  /** The menu to show: the only one, or the one in the address; null shows the list. */
  private chosen(place: Place): MenuEntry | null {
    if (place.menus.length === 1) {
      return place.menus[0];
    }
    const id = new URLSearchParams(this.window.location.search).get('menu');
    return place.menus.find((menu) => menu.menuId === id) ?? null;
  }

  private async snapshot(entry: MenuEntry, fresh: boolean): Promise<Snapshot> {
    const snapshot = await this.files.read<Snapshot>(entry.snapshotKey, fresh);
    if (!snapshot) {
      throw new Error('The menu file is missing.');
    }
    checkVersion(snapshot);
    return snapshot;
  }

  private start(): number {
    this.now.set(new Date());
    this.loading.set(true);
    this.notice.set(null);
    this.menu.set(null);
    return ++this.request;
  }

  private finish(notice: Notice | null): void {
    this.notice.set(notice);
    this.loading.set(false);
  }

  private async fail(request: number): Promise<void> {
    await this.texts.load();
    if (request === this.request) {
      this.finish('problem');
    }
  }
}

function checkVersion(file: { readonly schemaVersion: number }): void {
  if (file.schemaVersion !== SCHEMA_VERSION) {
    throw new Error(`Unknown file version ${file.schemaVersion}.`);
  }
}
