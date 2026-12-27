import { Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import { CatalogApi, CatalogSettings, CatalogStatus, ModifierGroup } from '../../core/catalog';
import { I18n, TranslatePipe } from '../../core/i18n';
import { pickLanguage, pickText } from '../../core/localized';
import { formatDelta } from '../../core/money';
import { groupRule } from './group-rule';

/** Modifier groups (FR-CAT-04): reusable choices such as "Choose a side" or "Extras". */
@Component({
  selector: 'adm-group-list',
  imports: [RouterLink, TranslatePipe],
  template: `
    <div class="page-header">
      <div class="page-header-text">
        <h1>{{ 'nav.modifierGroups' | t }}</h1>
        <p class="page-lead">{{ 'groups.lead' | t }}</p>
      </div>
      @if (access.can('catalog.edit')) {
        <a class="btn btn-primary" routerLink="/modifier-groups/new">+ {{ 'groups.add' | t }}</a>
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
    </div>

    @if (error()) {
      <p class="notice notice-error" role="alert">{{ 'error.generic' | t }}</p>
    } @else if (loading()) {
      <p class="muted" role="status">{{ 'common.loading' | t }}</p>
    } @else if (groups().length === 0) {
      <section class="empty-state">
        @if (status() === 'active') {
          <h2>{{ 'groups.emptyTitle' | t }}</h2>
          @if (access.can('catalog.edit')) {
            <p>{{ 'groups.emptyText' | t }}</p>
            <a class="btn btn-primary btn-small" routerLink="/modifier-groups/new"
              >+ {{ 'groups.add' | t }}</a
            >
          }
        } @else {
          <h2>{{ 'groups.emptyArchived' | t }}</h2>
        }
      </section>
    } @else {
      <ul class="item-list">
        @for (group of groups(); track group.id) {
          <li>
            <a class="item-row" [routerLink]="['/modifier-groups', group.id]">
              <span class="item-text">
                <span class="item-name"
                  ><bdi [attr.lang]="nameLang(group)">{{ name(group) }}</bdi></span
                >
                <span class="item-meta muted small"
                  ><bdi>{{ options(group) }}</bdi></span
                >
              </span>
              <span class="chip">{{ rule(group) }}</span>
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
export class GroupList implements OnInit {
  protected readonly access = inject(Access);
  private readonly catalog = inject(CatalogApi);
  private readonly i18n = inject(I18n);

  protected readonly statuses: readonly CatalogStatus[] = ['active', 'archived'];
  protected readonly status = signal<CatalogStatus>('active');
  protected readonly groups = signal<readonly ModifierGroup[]>([]);
  protected readonly loading = signal(true);
  protected readonly error = signal(false);
  private readonly settings = signal<CatalogSettings | null>(null);

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  protected show(status: CatalogStatus): void {
    if (status !== this.status()) {
      this.status.set(status);
      void this.load();
    }
  }

  protected name(group: ModifierGroup): string {
    return pickText(group.name, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  protected nameLang(group: ModifierGroup): string {
    return pickLanguage(group.name, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  protected rule(group: ModifierGroup): string {
    return groupRule(group, this.i18n);
  }

  protected options(group: ModifierGroup): string {
    const settings = this.settings();
    if (!settings) {
      return '';
    }
    return group.options
      .map((o) => {
        const name = pickText(o.name, this.i18n.lang(), settings.defaultLanguage);
        const delta = formatDelta(o.priceDelta, settings.currencyMinorUnits, this.i18n.lang());
        return delta ? `${name} ${delta}` : name;
      })
      .join(' · ');
  }

  private async load(): Promise<void> {
    this.loading.set(true);
    this.error.set(false);
    const status = this.status();
    try {
      const [settings, groups] = await Promise.all([
        this.catalog.settings(),
        this.catalog.listGroups(status),
      ]);
      if (status !== this.status()) {
        return;
      }
      this.settings.set(settings);
      this.groups.set(groups);
    } catch {
      this.error.set(true);
    } finally {
      this.loading.set(false);
    }
  }
}
