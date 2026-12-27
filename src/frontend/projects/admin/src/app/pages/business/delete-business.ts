import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import { BusinessProfile, BusinessStore } from '../../core/business';
import { BusinessDataApi, DataResult, Refusal } from '../../core/business-data';
import { I18n, TranslatePipe } from '../../core/i18n';
import { formatDateTime } from '../menus/publish-text';

/**
 * "Delete business" (D8-1, D8-4): the owner types the exact name to ask for the deletion, and can cancel it
 * until erasing starts. Cancelling never lifts a suspension, so the result says which state came back.
 */
@Component({
  selector: 'adm-delete-business',
  imports: [RouterLink, TranslatePipe],
  template: `
    @if (businesses.current(); as business) {
      <div class="narrow">
        <div class="page-header">
          <div class="page-header-text">
            <h1>{{ 'delete.title' | t }}</h1>
            <p class="page-lead">
              <bdi>{{ business.displayName }}</bdi>
            </p>
          </div>
        </div>

        <div class="stack">
          @if (cancelled()) {
            <p class="notice notice-success" role="status">
              {{ (business.suspended ? 'delete.keptSuspended' : 'delete.kept') | t }}
            </p>
          }
          @if (problem(); as p) {
            <p class="notice notice-error" role="alert">{{ 'delete.problem.' + p | t }}</p>
          }

          @if (!access.canEverywhere('tenant.delete')) {
            <p class="notice notice-warning" role="alert">{{ 'delete.problem.forbidden' | t }}</p>
          } @else if (business.status === 'deleting' || business.status === 'deleted') {
            <section class="card stack" aria-labelledby="erasing-title">
              <h2 id="erasing-title">{{ 'delete.erasing' | t }}</h2>
              <p>{{ 'delete.erasingText' | t }}</p>
            </section>
          } @else if (business.deletion; as deletion) {
            <section class="card stack" aria-labelledby="requested-title">
              <h2 id="requested-title">{{ 'delete.requested' | t }}</h2>
              <dl class="facts">
                <div>
                  <dt>{{ 'delete.requestedAt' | t }}</dt>
                  <dd>{{ date(deletion.requestedAt) }}</dd>
                </div>
                <div>
                  <dt>{{ 'delete.eraseAfter' | t }}</dt>
                  <dd>{{ date(deletion.eraseAfter) }}</dd>
                </div>
              </dl>
              <p>{{ 'delete.requestedText' | t }}</p>
              @if (business.suspended) {
                <p>{{ 'delete.staysSuspended' | t }}</p>
              }
              <div class="row">
                <button
                  type="button"
                  class="btn btn-primary"
                  [disabled]="busy()"
                  (click)="cancel()"
                >
                  {{ 'delete.keep' | t }}
                </button>
                <a class="btn" routerLink="/export-data">{{ 'export.title' | t }}</a>
              </div>
            </section>
          } @else {
            <section class="card stack" aria-labelledby="effects-title">
              <h2 id="effects-title">{{ 'delete.effects' | t }}</h2>
              <ul class="data-points">
                <li>{{ 'delete.effects.offline' | t }}</li>
                <li>{{ 'delete.effects.wait' | t }}</li>
                <li>{{ 'delete.effects.erased' | t }}</li>
              </ul>
              <p>
                {{ 'delete.exportFirst' | t }}
                <a routerLink="/export-data">{{ 'export.title' | t }}</a>
              </p>
            </section>

            <form class="card stack" (submit)="request($event, business)" novalidate>
              <div class="field">
                <label for="confirm-name">{{ 'delete.typeName' | t }}</label>
                <p id="confirm-hint">
                  <bdi class="exact-name">{{ business.displayName }}</bdi>
                </p>
                <input
                  id="confirm-name"
                  type="text"
                  dir="auto"
                  autocomplete="off"
                  autocapitalize="off"
                  spellcheck="false"
                  [value]="typed()"
                  (input)="type($event)"
                  aria-describedby="confirm-hint confirm-error"
                  [attr.aria-invalid]="nameWrong() ? 'true' : null"
                />
                <p id="confirm-error" class="field-error" role="alert">
                  @if (nameWrong()) {
                    {{ 'delete.nameWrong' | t }}
                  }
                </p>
              </div>
              <div>
                <button type="submit" class="btn btn-danger" [disabled]="busy()">
                  {{ 'delete.submit' | t }}
                </button>
              </div>
            </form>
          }
        </div>
      </div>
    }
  `,
})
export class DeleteBusiness implements OnInit {
  protected readonly businesses = inject(BusinessStore);
  protected readonly access = inject(Access);
  private readonly api = inject(BusinessDataApi);
  private readonly i18n = inject(I18n);

  protected readonly typed = signal('');
  protected readonly busy = signal(false);
  protected readonly cancelled = signal(false);
  private readonly refusal = signal<Refusal | null>(null);
  protected readonly nameWrong = computed(() => this.refusal() === 'name');
  protected readonly problem = computed(() => {
    const refusal = this.refusal();
    return refusal === 'name' || refusal === 'erasing' ? null : refusal;
  });

  /** Another owner may have asked for or cancelled the deletion since the business was opened. */
  ngOnInit(): Promise<void> {
    return this.businesses.refresh();
  }

  protected type(event: Event): void {
    this.typed.set((event.target as HTMLInputElement).value);
    this.refusal.set(null);
  }

  protected async request(event: Event, business: BusinessProfile): Promise<void> {
    event.preventDefault();
    this.cancelled.set(false);
    // The same rule as the API, which checks again (D8-1).
    if (this.typed().normalize() !== business.displayName.normalize()) {
      this.refusal.set('name');
      return;
    }
    await this.change(this.api.requestDeletion(this.typed()));
  }

  protected async cancel(): Promise<void> {
    if (await this.change(this.api.cancelDeletion())) {
      this.cancelled.set(true);
    }
  }

  protected date(iso: string): string {
    return formatDateTime(iso, this.i18n.lang());
  }

  private async change(request: Promise<DataResult<BusinessProfile>>): Promise<boolean> {
    this.busy.set(true);
    this.refusal.set(null);
    const result = await request;
    this.busy.set(false);
    if (result.kind === 'done') {
      this.typed.set('');
      this.businesses.changed(result.value);
      return true;
    }
    this.refusal.set(result.kind);
    if (result.kind !== 'failed' && result.kind !== 'forbidden') {
      await this.businesses.refresh(); // renamed, or erasing has started
    }
    return false;
  }
}
