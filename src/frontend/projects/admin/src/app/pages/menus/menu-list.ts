import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import { CatalogApi, CatalogSettings, FieldErrors } from '../../core/catalog';
import { I18n, TranslatePipe } from '../../core/i18n';
import { compact, directionOf, languageName, pickLanguage, pickText } from '../../core/localized';
import { MenuStatus, MenuSummary, MenusApi } from '../../core/menus';
import { PublicationStatus, PublishingApi } from '../../core/publishing';
import { MAX_NAME, emptyText } from '../catalog/item-form';

/** Menus (FR-MENU-01): drafts and archived menus, with a quick create form. */
@Component({
  selector: 'adm-menu-list',
  imports: [RouterLink, TranslatePipe],
  template: `
    <div class="page-header">
      <div class="page-header-text">
        <h1>{{ 'nav.menus' | t }}</h1>
        <p class="page-lead">{{ 'menus.lead' | t }}</p>
      </div>
      @if (!creating() && access.canEverywhere('menu.edit')) {
        <button type="button" class="btn btn-primary" (click)="startCreate()">
          + {{ 'menus.add' | t }}
        </button>
      }
    </div>

    @if (creating() && settings(); as settings) {
      <form class="card create-card" (submit)="$event.preventDefault(); create()" novalidate>
        <div class="card-header">
          <h2>{{ 'menus.createTitle' | t }}</h2>
        </div>
        <div class="lang-columns">
          @for (tag of languages(); track tag; let first = $first) {
            <div class="field" [attr.lang]="tag" [attr.dir]="dir(tag)">
              <label [for]="'menu-name-' + tag">
                {{ 'menus.name' | t }} · {{ languageLabel(tag) }}
                @if (first) {
                  <span class="chip">{{ 'item.defaultLanguage' | t }}</span>
                }
              </label>
              <input
                [id]="'menu-name-' + tag"
                [value]="newName[tag]"
                (input)="newName[tag] = value($event)"
                [attr.maxlength]="maxName"
                [placeholder]="first ? ('menus.namePlaceholder' | t) : ''"
                [attr.aria-invalid]="first && createError() ? 'true' : null"
              />
              @if (first && createError(); as message) {
                <p class="field-error" dir="auto">{{ message | t }}</p>
              }
            </div>
          }
        </div>
        <div class="card-footer">
          <button type="button" class="btn" (click)="creating.set(false)">
            {{ 'common.cancel' | t }}
          </button>
          <button type="submit" class="btn btn-primary" [disabled]="busy()">
            {{ (busy() ? 'common.saving' : 'menus.create') | t }}
          </button>
        </div>
      </form>
    }

    <div class="toolbar">
      <div class="segmented" role="group" [attr.aria-label]="'catalog.statusFilter' | t">
        @for (option of statuses; track option) {
          <button type="button" [attr.aria-pressed]="status() === option" (click)="show(option)">
            {{ 'menus.status.' + option | t }}
          </button>
        }
      </div>
    </div>

    @if (error()) {
      <p class="notice notice-error" role="alert">{{ 'error.generic' | t }}</p>
    } @else if (loading()) {
      <p class="muted" role="status">{{ 'common.loading' | t }}</p>
    } @else if (menus().length === 0) {
      <section class="empty-state">
        @if (status() === 'draft') {
          <h2>{{ 'menus.emptyTitle' | t }}</h2>
          @if (access.canEverywhere('menu.edit')) {
            <p>{{ 'menus.emptyText' | t }}</p>
          }
        } @else {
          <h2>{{ 'menus.emptyArchived' | t }}</h2>
        }
      </section>
    } @else {
      <ul class="item-list">
        @for (menu of menus(); track menu.id) {
          <li>
            <a class="item-row" [routerLink]="['/menus', menu.id]">
              <span class="item-thumb" aria-hidden="true">
                <svg
                  class="icon"
                  viewBox="0 0 24 24"
                  fill="none"
                  stroke="currentColor"
                  stroke-width="1.8"
                  stroke-linecap="round"
                  stroke-linejoin="round"
                >
                  <path d="M5 4h11a3 3 0 0 1 3 3v13H8a3 3 0 0 1-3-3z" />
                  <path d="M9 9h6" />
                  <path d="M9 13h6" />
                </svg>
              </span>
              <span class="item-text">
                <span class="item-name"
                  ><bdi [attr.lang]="nameLang(menu)">{{ name(menu) }}</bdi></span
                >
                <span class="item-meta">
                  <span class="muted small">{{ locationsText(menu) }}</span>
                  @switch (publications()[menu.id]) {
                    @case ('LIVE') {
                      <span class="chip chip-success chip-dot">{{ 'menus.live' | t }}</span>
                    }
                    @case ('UNPUBLISHED') {
                      <span class="chip">{{ 'menus.offline' | t }}</span>
                    }
                    @case ('NOT_PUBLISHED') {
                      <span class="chip">{{ 'menus.notPublished' | t }}</span>
                    }
                  }
                  @if (menu.hasUnpublishedChanges && publications()[menu.id] !== 'NOT_PUBLISHED') {
                    <span class="chip chip-warning chip-dot">{{ 'menus.unpublished' | t }}</span>
                  }
                </span>
              </span>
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
        }
      </ul>
    }
  `,
})
export class MenuList implements OnInit {
  protected readonly access = inject(Access);
  private readonly api = inject(MenusApi);
  private readonly publishing = inject(PublishingApi);
  private readonly catalog = inject(CatalogApi);
  private readonly router = inject(Router);
  private readonly i18n = inject(I18n);

  protected readonly maxName = MAX_NAME;
  protected readonly statuses: readonly MenuStatus[] = ['draft', 'archived'];
  protected readonly status = signal<MenuStatus>('draft');
  protected readonly menus = signal<readonly MenuSummary[]>([]);
  /** What is live, per menu: read after the list, which is usable without it. */
  protected readonly publications = signal<Readonly<Record<string, PublicationStatus>>>({});
  protected readonly loading = signal(true);
  protected readonly error = signal(false);
  protected readonly settings = signal<CatalogSettings | null>(null);
  protected readonly creating = signal(false);
  protected readonly busy = signal(false);
  protected readonly createError = signal<string | null>(null);
  protected newName: Record<string, string> = {};

  protected readonly languages = computed(() => {
    const s = this.settings();
    return s
      ? [s.defaultLanguage, ...s.supportedLanguages.filter((t) => t !== s.defaultLanguage)]
      : [];
  });

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  protected show(status: MenuStatus): void {
    if (status !== this.status()) {
      this.status.set(status);
      void this.load();
    }
  }

  protected startCreate(): void {
    this.newName = emptyText(this.languages());
    this.createError.set(null);
    this.creating.set(true);
  }

  protected async create(): Promise<void> {
    const settings = this.settings();
    if (!settings || this.busy()) {
      return;
    }
    const name = compact(this.newName);
    if (!name[settings.defaultLanguage]) {
      this.createError.set('menus.error.nameRequired');
      return;
    }
    this.busy.set(true);
    const result = await this.api.create(name, {});
    this.busy.set(false);
    if (result.kind === 'saved') {
      await this.router.navigate(['/menus', result.value.id]);
    } else {
      this.createError.set(result.kind === 'forbidden' ? 'error.forbidden' : firstError(result));
    }
  }

  protected value(event: Event): string {
    return (event.target as HTMLInputElement).value;
  }

  protected name(menu: MenuSummary): string {
    return pickText(menu.name, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  protected nameLang(menu: MenuSummary): string {
    return pickLanguage(menu.name, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  protected languageLabel(tag: string): string {
    return languageName(tag, this.i18n.lang());
  }

  protected dir(tag: string): string {
    return directionOf(tag);
  }

  protected locationsText(menu: MenuSummary): string {
    const count = menu.locationIds.length;
    return count === 0
      ? this.i18n.t('menus.noLocations')
      : this.i18n.t(count === 1 ? 'menus.oneLocation' : 'menus.locations', {
          count: String(count),
        });
  }

  private async load(): Promise<void> {
    this.loading.set(true);
    this.error.set(false);
    const status = this.status();
    try {
      const [settings, menus] = await Promise.all([this.catalog.settings(), this.api.list(status)]);
      if (status !== this.status()) {
        return;
      }
      this.settings.set(settings);
      this.menus.set(menus);
      void this.loadPublications(menus);
    } catch {
      this.error.set(true);
    } finally {
      this.loading.set(false);
    }
  }

  private async loadPublications(menus: readonly MenuSummary[]): Promise<void> {
    await Promise.all(
      menus.map(async ({ id }) => {
        const publication = await this.publishing.publication(id).catch(() => null);
        if (publication) {
          this.publications.update((known) => ({ ...known, [id]: publication.status }));
        }
      }),
    );
  }
}

function firstError(result: { kind: string; errors?: FieldErrors }): string {
  return result.kind === 'invalid' ? 'form.checkFields' : 'error.generic';
}
