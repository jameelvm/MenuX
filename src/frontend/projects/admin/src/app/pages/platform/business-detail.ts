import { Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { BusinessStore } from '../../core/business';
import { I18n, TranslatePipe } from '../../core/i18n';
import {
  MAX_REASON,
  PlatformApi,
  PlatformBusinessDetail,
  PlatformRefusal,
  PlatformResult,
} from '../../core/platform';
import { formatDateTime, isolate } from '../menus/publish-text';
import { BusinessStatus } from './business-status';

/** Super Admin: suspend a business with a required internal reason, reactivate it, and see the history (D8-9). */
@Component({
  selector: 'adm-platform-business',
  imports: [BusinessStatus, RouterLink, TranslatePipe],
  template: `
    <div class="narrow">
      <div class="page-header">
        <div class="page-header-text">
          <nav class="breadcrumb" [attr.aria-label]="'a11y.breadcrumb' | t">
            <a routerLink="/platform/businesses">{{ 'platform.title' | t }}</a>
          </nav>
          @if (detail(); as d) {
            <h1>
              <bdi>{{ d.business.displayName }}</bdi>
            </h1>
          }
        </div>
      </div>

      <div class="stack">
        @if (done(); as key) {
          <p class="notice notice-success" role="status">{{ key | t }}</p>
        }
        @if (problem(); as p) {
          <p class="notice notice-error" role="alert">{{ 'platform.problem.' + p | t }}</p>
        }

        @if (detail(); as d) {
          <section class="card" [attr.aria-label]="'platform.facts' | t">
            <dl class="facts">
              <div>
                <dt>{{ 'platform.status' | t }}</dt>
                <dd><adm-business-status [business]="d.business" /></dd>
              </div>
              <div>
                <dt>{{ 'platform.address' | t }}</dt>
                <dd dir="ltr">{{ d.business.slug }}</dd>
              </div>
              <div>
                <dt>{{ 'platform.created' | t }}</dt>
                <dd>{{ date(d.business.createdAt) }}</dd>
              </div>
            </dl>
          </section>

          @if (d.business.suspendedAt) {
            <section class="card stack" aria-labelledby="reactivate-title">
              <h2 id="reactivate-title">{{ 'platform.reactivate' | t }}</h2>
              <p>
                {{
                  (d.business.deletionRequestedAt
                    ? 'platform.reactivateDeletion'
                    : 'platform.reactivateText'
                  ) | t
                }}
              </p>
              <div>
                <button
                  type="button"
                  class="btn btn-primary"
                  [disabled]="busy()"
                  (click)="reactivate()"
                >
                  {{ 'platform.reactivate' | t }}
                </button>
              </div>
            </section>
          } @else if (canSuspend()) {
            <form class="card stack" (submit)="$event.preventDefault(); suspend()" novalidate>
              <h2>{{ 'platform.suspend' | t }}</h2>
              <ul class="data-points">
                <li>{{ 'platform.effect.offline' | t }}</li>
                <li>{{ 'platform.effect.readOnly' | t }}</li>
                <li>{{ 'platform.effect.owner' | t }}</li>
              </ul>
              <div class="field">
                <label for="reason">{{ 'platform.reason' | t }}</label>
                <textarea
                  id="reason"
                  dir="auto"
                  rows="3"
                  required
                  [attr.maxlength]="maxReason"
                  [value]="reason()"
                  (input)="type($event)"
                  aria-describedby="reason-hint reason-error"
                  [attr.aria-invalid]="reasonMissing() ? 'true' : null"
                ></textarea>
                <p id="reason-hint" class="field-hint">{{ 'platform.reasonHint' | t }}</p>
                <p id="reason-error" class="field-error" role="alert">
                  @if (reasonMissing()) {
                    {{ 'platform.reasonMissing' | t }}
                  }
                </p>
              </div>
              <div>
                <button type="submit" class="btn btn-danger" [disabled]="busy()">
                  {{ 'platform.suspend' | t }}
                </button>
              </div>
            </form>
          }

          <section class="card stack" aria-labelledby="history-title">
            <div class="stack-tight">
              <h2 id="history-title">{{ 'platform.history' | t }}</h2>
              <p class="muted small">{{ 'platform.historyHint' | t }}</p>
            </div>
            @if (d.history.length === 0) {
              <p class="muted">{{ 'platform.historyEmpty' | t }}</p>
            } @else {
              <ol class="suspension-history">
                @for (event of d.history; track $index) {
                  <li>
                    <strong>{{ 'platform.event.' + event.action | t }}</strong>
                    <span class="muted small">
                      {{ date(event.at) }} · {{ 'platform.by' | t: { name: person(event.by) } }}
                    </span>
                    @if (event.reason) {
                      <p class="suspension-reason" dir="auto">{{ event.reason }}</p>
                    }
                  </li>
                }
              </ol>
            }
          </section>
        } @else if (!problem()) {
          <p class="muted" role="status">{{ 'common.loading' | t }}</p>
        } @else {
          <div>
            <button type="button" class="btn" (click)="load()">{{ 'common.retry' | t }}</button>
          </div>
        }
      </div>
    </div>
  `,
})
export class BusinessDetail implements OnInit {
  readonly businessId = input.required<string>();

  private readonly api = inject(PlatformApi);
  private readonly businesses = inject(BusinessStore);
  private readonly i18n = inject(I18n);

  protected readonly maxReason = MAX_REASON;
  protected readonly detail = signal<PlatformBusinessDetail | null>(null);
  protected readonly reason = signal('');
  protected readonly reasonMissing = signal(false);
  protected readonly busy = signal(false);
  protected readonly problem = signal<Exclude<PlatformRefusal, 'reason'> | null>(null);
  protected readonly done = signal<string | null>(null);
  protected readonly canSuspend = computed(() =>
    ['active', 'pending_deletion'].includes(this.detail()?.business.status ?? ''),
  );

  ngOnInit(): Promise<void> {
    return this.load();
  }

  protected async load(): Promise<void> {
    this.problem.set(null);
    this.apply(await this.api.get(this.businessId()));
  }

  protected type(event: Event): void {
    this.reason.set((event.target as HTMLTextAreaElement).value);
    this.reasonMissing.set(false);
  }

  protected async suspend(): Promise<void> {
    if (!this.reason().trim()) {
      this.reasonMissing.set(true);
      return;
    }
    await this.change(
      this.api.suspend(this.businessId(), this.reason().trim()),
      'platform.suspended',
    );
  }

  protected reactivate(): Promise<void> {
    return this.change(this.api.reactivate(this.businessId()), 'platform.reactivated');
  }

  protected date(iso: string): string {
    return formatDateTime(iso, this.i18n.lang());
  }

  protected person(name: string | null): string {
    return name ? isolate(name) : this.i18n.t('platform.unknownPerson');
  }

  private async change(
    request: Promise<PlatformResult<PlatformBusinessDetail>>,
    success: string,
  ): Promise<void> {
    if (this.busy()) {
      return;
    }
    this.busy.set(true);
    this.problem.set(null);
    this.done.set(null);
    const result = await request;
    this.busy.set(false);
    this.apply(result);
    if (result.kind === 'done') {
      this.reason.set('');
      this.done.set(success);
      if (this.businesses.selectedId() === this.businessId()) {
        await this.businesses.refresh(); // the notice at the top belongs to this business
      }
    } else if (result.kind === 'changed') {
      const latest = await this.api.get(this.businessId()); // keeps the typed reason and the message
      if (latest.kind === 'done') {
        this.detail.set(latest.value);
      }
    }
  }

  private apply(result: PlatformResult<PlatformBusinessDetail>): void {
    if (result.kind === 'done') {
      this.detail.set(result.value);
    } else if (result.kind === 'reason') {
      this.reasonMissing.set(true);
    } else {
      this.problem.set(result.kind);
    }
  }
}
