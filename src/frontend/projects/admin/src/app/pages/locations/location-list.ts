import { Component, OnInit, computed, inject, signal, viewChild } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import { I18n, TranslatePipe } from '../../core/i18n';
import { Location, LocationStatus, LocationsApi } from '../../core/locations';
import { isKnownType, lacksTaxSetting } from './location-form';
import { DeactivateDialog } from './status-dialog';

/** Router state the editor passes back to the list. */
export interface LocationListState {
  readonly notice?: 'created' | 'createdHidden';
}

/** Locations (outlets) of the business (ADR-13, doc 13 D4-8): list, add, edit, deactivate, reactivate. */
@Component({
  selector: 'adm-location-list',
  imports: [RouterLink, TranslatePipe, DeactivateDialog],
  template: `
    <div class="page-header">
      <div class="page-header-text">
        <h1>{{ 'nav.locations' | t }}</h1>
        <p class="page-lead">{{ 'locations.lead' | t }}</p>
      </div>
      @if (access.can('location.manage')) {
        <a class="btn btn-primary" routerLink="/locations/new">+ {{ 'locations.add' | t }}</a>
      }
    </div>

    @if (notice(); as n) {
      <p
        class="notice editor-notice"
        [class.notice-error]="n.kind === 'error'"
        [class.notice-success]="n.kind === 'success'"
        [class.notice-warning]="n.kind === 'warning'"
        [attr.role]="n.kind === 'error' ? 'alert' : 'status'"
      >
        {{ n.key | t: n.params }}
      </p>
    }

    <div class="toolbar">
      <div class="segmented" role="group" [attr.aria-label]="'locations.statusFilter' | t">
        @for (option of statuses; track option) {
          <button
            type="button"
            [attr.aria-pressed]="status() === option"
            (click)="status.set(option)"
          >
            {{ 'locations.status.' + option | t }}
            @if (!loading() && !error()) {
              <span class="muted small">({{ count(option) }})</span>
            }
          </button>
        }
      </div>
    </div>

    @if (error()) {
      <div class="notice notice-error" role="alert">
        <div class="stack-tight">
          <span>{{ 'error.generic' | t }}</span>
          <div>
            <button type="button" class="btn btn-small" (click)="load()">
              {{ 'common.retry' | t }}
            </button>
          </div>
        </div>
      </div>
    } @else if (loading()) {
      <p class="muted" role="status">{{ 'common.loading' | t }}</p>
    } @else if (shown().length === 0) {
      <section class="empty-state">
        @if (status() === 'active') {
          <h2>{{ 'locations.emptyTitle' | t }}</h2>
          @if (access.can('location.manage')) {
            <p>{{ 'locations.emptyText' | t }}</p>
            <a class="btn btn-primary btn-small" routerLink="/locations/new"
              >+ {{ 'locations.add' | t }}</a
            >
          }
        } @else {
          <h2>{{ 'locations.emptyInactive' | t }}</h2>
        }
      </section>
    } @else {
      <ul class="item-list">
        @for (location of shown(); track location.id) {
          <li class="location-row">
            <a class="location-main" [routerLink]="['/locations', location.id]">
              <span class="item-text">
                <span class="item-name"
                  ><bdi>{{ location.name }}</bdi></span
                >
                <span class="location-meta muted small">
                  <span
                    ><bdi>{{ typeLabel(location.locationType) }}</bdi></span
                  >
                  <span dir="ltr">{{ location.timezone }}</span>
                  <span dir="ltr">{{ location.currency }}</span>
                </span>
              </span>
              @if (lacksTax(location)) {
                <span class="chip chip-warning">{{ 'locations.taxMissingChip' | t }}</span>
              }
              @if (location.status === 'active') {
                <span class="chip chip-success chip-dot">{{ 'locations.status.active' | t }}</span>
              } @else {
                <span class="chip chip-dot">{{ 'locations.status.inactive' | t }}</span>
              }
            </a>
            <div class="row row-tight location-actions">
              <a
                class="btn btn-small btn-quiet"
                [routerLink]="['/locations', location.id, 'qr-codes']"
                >{{ 'qr.title' | t }}<span class="visually-hidden"> {{ location.name }}</span></a
              >
              @if (access.can('location.manage')) {
                <a
                  class="btn btn-small btn-quiet"
                  [routerLink]="['/locations', location.id]"
                  [attr.aria-label]="'locations.editNamed' | t: { name: location.name }"
                  >{{ 'common.edit' | t }}</a
                >
                @if (location.status === 'active') {
                  <button
                    type="button"
                    class="btn btn-small btn-quiet btn-danger-text"
                    [disabled]="busy()"
                    (click)="askDeactivate(location)"
                    [attr.aria-label]="'locations.deactivateNamed' | t: { name: location.name }"
                  >
                    {{ 'locations.deactivate' | t }}
                  </button>
                } @else {
                  <button
                    type="button"
                    class="btn btn-small"
                    [disabled]="busy()"
                    (click)="setStatus(location, 'active')"
                    [attr.aria-label]="'locations.reactivateNamed' | t: { name: location.name }"
                  >
                    {{ 'locations.reactivate' | t }}
                  </button>
                }
              }
            </div>
          </li>
        }
      </ul>
    }

    <adm-deactivate-dialog [name]="pending()?.name ?? ''" (confirmed)="confirmDeactivate()" />
  `,
})
export class LocationList implements OnInit {
  protected readonly lacksTax = lacksTaxSetting;
  protected readonly access = inject(Access);
  private readonly api = inject(LocationsApi);
  private readonly i18n = inject(I18n);
  private readonly router = inject(Router);
  private readonly dialog = viewChild.required(DeactivateDialog);

  protected readonly statuses: readonly LocationStatus[] = ['active', 'inactive'];
  protected readonly status = signal<LocationStatus>('active');
  protected readonly locations = signal<readonly Location[]>([]);
  protected readonly loading = signal(true);
  protected readonly error = signal(false);
  protected readonly busy = signal(false);
  protected readonly pending = signal<Location | null>(null);
  protected readonly notice = signal<{
    kind: 'error' | 'success' | 'warning';
    key: string;
    params?: Record<string, string>;
  } | null>(null);

  protected readonly shown = computed(() =>
    this.locations().filter((l) => l.status === this.status()),
  );

  constructor() {
    const state = this.router.getCurrentNavigation()?.extras.state as LocationListState | undefined;
    if (state?.notice === 'createdHidden') {
      this.notice.set({ kind: 'warning', key: 'locations.createdHidden' });
    } else if (state?.notice === 'created') {
      this.notice.set({ kind: 'success', key: 'locations.created' });
    }
  }

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  protected count(status: LocationStatus): number {
    return this.locations().filter((l) => l.status === status).length;
  }

  protected typeLabel(type: string | null): string {
    if (!type) {
      return this.i18n.t('locations.type.none');
    }
    return isKnownType(type) ? this.i18n.t(`businessType.${type}`) : type;
  }

  protected askDeactivate(location: Location): void {
    this.pending.set(location);
    this.dialog().open();
  }

  protected async confirmDeactivate(): Promise<void> {
    const location = this.pending();
    if (location) {
      await this.setStatus(location, 'inactive');
    }
  }

  protected async setStatus(location: Location, status: LocationStatus): Promise<void> {
    this.busy.set(true);
    this.notice.set(null);
    const result = await this.api.setStatus(location.id, status);
    this.busy.set(false);
    switch (result.kind) {
      case 'saved':
        this.locations.update((all) => all.map((l) => (l.id === location.id ? result.value : l)));
        this.notice.set({
          kind: 'success',
          key: status === 'active' ? 'locations.reactivated' : 'locations.deactivated',
          params: { name: location.name },
        });
        return;
      case 'forbidden':
        this.notice.set({ kind: 'error', key: 'error.forbidden' });
        return;
      case 'not-found':
        this.notice.set({ kind: 'error', key: 'locations.notFound' });
        await this.load();
        return;
      default:
        this.notice.set({ kind: 'error', key: 'error.generic' });
    }
  }

  protected async load(): Promise<void> {
    this.loading.set(true);
    this.error.set(false);
    try {
      this.locations.set(await this.api.list());
    } catch {
      this.error.set(true);
    } finally {
      this.loading.set(false);
    }
  }
}
