import { Component, OnDestroy, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import { CatalogApi, CatalogItem, CatalogSettings, CatalogStatus } from '../../core/catalog';
import { I18n, TranslatePipe } from '../../core/i18n';
import { formatList, pickLanguage, pickText } from '../../core/localized';
import { AssetLookup, MediaApi, renditionUrl } from '../../core/media';
import { formatMoney } from '../../core/money';

type Thumb =
  { kind: 'none' } | { kind: 'image'; url: string } | { kind: 'missing' } | { kind: 'pending' };

/** Catalog items: active or archived, newest page first by name, with photo, price and allergen summary. */
@Component({
  selector: 'adm-catalog-list',
  imports: [RouterLink, TranslatePipe],
  template: `
    <div class="page-header">
      <div class="page-header-text">
        <h1>{{ 'nav.catalog' | t }}</h1>
        <p class="page-lead">{{ 'catalog.lead' | t }}</p>
      </div>
      @if (access.can('catalog.edit')) {
        <a class="btn btn-primary" routerLink="/catalog/new">+ {{ 'catalog.add' | t }}</a>
      }
    </div>

    <div class="toolbar">
      <div class="segmented" role="group" [attr.aria-label]="'catalog.statusFilter' | t">
        @for (option of statuses; track option) {
          <button type="button" [attr.aria-pressed]="status() === option" (click)="show(option)">
            {{ 'catalog.status.' + option | t }}
          </button>
        }
      </div>
      <div class="field toolbar-search">
        <label for="search" class="visually-hidden">{{ 'catalog.search' | t }}</label>
        <input
          id="search"
          type="search"
          [placeholder]="'catalog.search' | t"
          maxlength="100"
          [value]="query()"
          (input)="search($event)"
        />
      </div>
    </div>

    @if (error()) {
      <p class="notice notice-error" role="alert">{{ 'error.generic' | t }}</p>
    }

    @if (loading() && items().length === 0) {
      <p class="muted" role="status">
        {{ (activeQuery() ? 'catalog.searching' : 'common.loading') | t }}
      </p>
    } @else if (items().length === 0 && !error() && !activeQuery()) {
      <section class="empty-state">
        <span class="tile-icon" aria-hidden="true">
          <svg
            class="icon"
            viewBox="0 0 24 24"
            fill="none"
            stroke="currentColor"
            stroke-width="1.8"
            stroke-linecap="round"
            stroke-linejoin="round"
          >
            <path d="M4 4h7v7H4z" />
            <path d="M13 4h7v7h-7z" />
            <path d="M4 13h7v7H4z" />
            <path d="M13 13h7v7h-7z" />
          </svg>
        </span>
        @if (status() === 'active') {
          <h2>{{ 'catalog.emptyTitle' | t }}</h2>
          @if (access.can('catalog.edit')) {
            <p>{{ 'catalog.emptyText' | t }}</p>
            <a class="btn btn-primary btn-small" routerLink="/catalog/new"
              >+ {{ 'catalog.add' | t }}</a
            >
          }
        } @else {
          <h2>{{ 'catalog.emptyArchived' | t }}</h2>
        }
      </section>
    } @else {
      <ul class="item-list" [attr.aria-busy]="loading()">
        @for (item of items(); track item.id) {
          <li>
            <a class="item-row" [routerLink]="['/catalog', item.id]">
              @switch (thumb(item).kind) {
                @case ('image') {
                  <img class="item-thumb" [src]="thumbUrl(item)" alt="" />
                }
                @case ('missing') {
                  <span
                    class="item-thumb item-thumb-missing"
                    [attr.title]="'photo.missing.title' | t"
                  >
                    <svg
                      class="icon"
                      viewBox="0 0 24 24"
                      fill="none"
                      stroke="currentColor"
                      stroke-width="1.8"
                      stroke-linecap="round"
                      stroke-linejoin="round"
                      aria-hidden="true"
                    >
                      <path d="M12 9v4" />
                      <path d="M12 17h.01" />
                      <path
                        d="M10.3 3.9L1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z"
                      />
                    </svg>
                  </span>
                }
                @default {
                  <span class="item-thumb" aria-hidden="true">
                    <svg
                      class="icon"
                      viewBox="0 0 24 24"
                      fill="none"
                      stroke="currentColor"
                      stroke-width="1.6"
                      stroke-linecap="round"
                      stroke-linejoin="round"
                    >
                      <rect x="3" y="5" width="18" height="14" rx="2" />
                      <path d="M3 15l5-5 4 4 3-3 6 6" />
                    </svg>
                  </span>
                }
              }
              <span class="item-text">
                <span class="item-name"
                  ><bdi [attr.lang]="nameLang(item)">{{ name(item) }}</bdi></span
                >
                <span class="item-meta">
                  @if (thumb(item).kind === 'missing') {
                    <span class="chip chip-warning">{{ 'photo.missing.title' | t }}</span>
                  }
                  @for (code of item.dietary; track code) {
                    <span class="chip chip-success">{{ 'dietary.' + code | t }}</span>
                  }
                  @if (item.allergens.length > 0) {
                    <span class="muted small">{{
                      'catalog.contains' | t: { list: allergens(item) }
                    }}</span>
                  }
                </span>
              </span>
              <span class="item-price"
                ><bdi>{{ price(item) }}</bdi></span
              >
              <svg
                class="icon icon-directional item-chevron"
                viewBox="0 0 24 24"
                fill="none"
                stroke="currentColor"
                stroke-width="2"
                stroke-linecap="round"
                stroke-linejoin="round"
                aria-hidden="true"
              >
                <path d="M9 6l6 6-6 6" />
              </svg>
            </a>
          </li>
        } @empty {
          @if (!error()) {
            <li class="muted" role="status">
              @if (cursor()) {
                {{ 'catalog.searchPartial' | t }}
              } @else {
                {{ 'catalog.noMatch' | t: { query: activeQuery() } }}
              }
            </li>
          }
        }
      </ul>
      @if (cursor()) {
        <div class="load-more">
          <button type="button" class="btn" (click)="loadMore()" [disabled]="loading()">
            {{
              (loading()
                ? 'common.loading'
                : activeQuery() && items().length === 0
                  ? 'catalog.searchMore'
                  : 'catalog.loadMore'
              ) | t
            }}
          </button>
        </div>
      }
    }
  `,
})
export class CatalogList implements OnInit, OnDestroy {
  protected readonly access = inject(Access);
  private readonly catalog = inject(CatalogApi);
  private readonly media = inject(MediaApi);
  private readonly i18n = inject(I18n);

  protected readonly statuses: readonly CatalogStatus[] = ['active', 'archived'];
  protected readonly status = signal<CatalogStatus>('active');
  protected readonly items = signal<readonly CatalogItem[]>([]);
  protected readonly cursor = signal<string | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal(false);
  /** What is typed in the search box. */
  protected readonly query = signal('');
  /** The search the shown items belong to (trimmed; '' = the plain list). */
  protected readonly activeQuery = signal('');
  private readonly settings = signal<CatalogSettings | null>(null);
  private readonly thumbs = signal<Readonly<Record<string, Thumb>>>({});

  /** Each request gets a number; a response is applied only if no newer request started meanwhile. */
  private request = 0;
  private debounce: ReturnType<typeof setTimeout> | undefined;

  async ngOnInit(): Promise<void> {
    try {
      this.settings.set(await this.catalog.settings());
    } catch {
      this.error.set(true);
      return;
    }
    await this.load(true);
  }

  ngOnDestroy(): void {
    clearTimeout(this.debounce);
  }

  protected show(status: CatalogStatus): void {
    if (status !== this.status()) {
      this.status.set(status);
      clearTimeout(this.debounce);
      this.activeQuery.set(this.query().trim());
      void this.load(true);
    }
  }

  /** Searches the whole catalog on the server ~300 ms after typing stops (doc 07 C9). */
  protected search(event: Event): void {
    this.query.set((event.target as HTMLInputElement).value);
    clearTimeout(this.debounce);
    this.debounce = setTimeout(() => {
      const query = this.query().trim();
      if (query !== this.activeQuery()) {
        this.activeQuery.set(query);
        void this.load(true);
      }
    }, SEARCH_DELAY_MS);
  }

  protected loadMore(): void {
    void this.load(false);
  }

  protected name(item: CatalogItem): string {
    return pickText(item.name, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  protected nameLang(item: CatalogItem): string {
    return pickLanguage(item.name, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  protected price(item: CatalogItem): string {
    const settings = this.settings();
    if (!settings) {
      return '';
    }
    const format = (amount: number) =>
      formatMoney(
        { amount, currency: settings.currency },
        settings.currencyMinorUnits,
        this.i18n.lang(),
      );
    if (item.variants.length > 0) {
      const lowest = Math.min(...item.variants.map((v) => v.price.amount));
      return this.i18n.t('catalog.sizesFrom', {
        count: String(item.variants.length),
        price: format(lowest),
      });
    }
    return item.price ? format(item.price.amount) : '';
  }

  protected allergens(item: CatalogItem): string {
    return formatList(
      item.allergens.map((code) => this.i18n.t(`allergen.${code}`)),
      this.i18n.lang(),
    );
  }

  protected thumb(item: CatalogItem): Thumb {
    return item.imageAssetId
      ? (this.thumbs()[item.imageAssetId] ?? { kind: 'pending' })
      : { kind: 'none' };
  }

  protected thumbUrl(item: CatalogItem): string | null {
    const thumb = this.thumb(item);
    return thumb.kind === 'image' ? thumb.url : null;
  }

  /** A reset starts the list again (status or search changed); otherwise the next page is appended. */
  private async load(reset: boolean): Promise<void> {
    const request = ++this.request;
    this.loading.set(true);
    this.error.set(false);
    if (reset) {
      this.cursor.set(null);
    }
    try {
      const page = await this.catalog.listItems(
        this.status(),
        reset ? null : this.cursor(),
        PAGE_SIZE,
        this.activeQuery(),
      );
      if (request !== this.request) {
        return; // a newer status, search or page request replaced this one
      }
      this.items.set(reset ? page.items : [...this.items(), ...page.items]);
      this.cursor.set(page.nextCursor);
      void this.loadThumbs(page.items);
    } catch {
      if (request === this.request) {
        this.error.set(true);
      }
    } finally {
      if (request === this.request) {
        this.loading.set(false);
      }
    }
  }

  /** One lookup per image (cached); a deleted image shows the missing-image state. */
  private async loadThumbs(items: readonly CatalogItem[]): Promise<void> {
    const ids = [...new Set(items.map((i) => i.imageAssetId).filter((id): id is string => !!id))];
    await Promise.all(
      ids.map(async (id) => {
        let thumb: Thumb;
        try {
          thumb = toThumb(await this.media.get(id));
        } catch {
          thumb = { kind: 'none' };
        }
        this.thumbs.update((current) => ({ ...current, [id]: thumb }));
      }),
    );
  }
}

const PAGE_SIZE = 50;
const SEARCH_DELAY_MS = 300;

function toThumb(lookup: AssetLookup): Thumb {
  if (lookup === 'missing') {
    return { kind: 'missing' };
  }
  const url = lookup.status === 'ready' ? renditionUrl(lookup, 120) : null;
  return url ? { kind: 'image', url } : { kind: 'none' };
}
