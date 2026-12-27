import { Component, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { I18n, TranslatePipe } from '../../core/i18n';
import { DeletionStage, PlatformApi } from '../../core/platform';
import { formatDateTime } from '../menus/publish-text';
import { AutoRefresh } from './auto-refresh';
import { DeletionState } from './deletion-state';

export const STAGE_MODULES = [
  'publishing',
  'audit',
  'catalog',
  'identity',
  'media',
  'menus',
  'tenancy',
] as const;
const FAILURE_CODES = [
  'storage_unavailable',
  'login_service_unavailable',
  'database_unavailable',
  'timeout',
  'unexpected',
];

/** Super Admin: one business deletion with its stages. Read-only: MenuX retries by itself (D8-7). */
@Component({
  selector: 'adm-platform-deletion',
  imports: [DeletionState, RouterLink, TranslatePipe],
  template: `
    <div class="narrow">
      <div class="page-header">
        <div class="page-header-text">
          <nav class="breadcrumb" [attr.aria-label]="'a11y.breadcrumb' | t">
            <a routerLink="/platform/deletions">{{ 'deletions.title' | t }}</a>
          </nav>
          @if (page.data(); as d) {
            <h1>
              @if (d.name) {
                <bdi>{{ d.name }}</bdi>
              } @else {
                {{ 'deletions.erasedBusiness' | t }}
              }
            </h1>
          }
        </div>
      </div>

      <div class="stack">
        @if (page.problem(); as problem) {
          <div class="notice notice-error" role="alert">
            <div class="stack-tight">
              <span>{{
                (problem === 'gone'
                  ? 'deletions.gone'
                  : page.data()
                    ? 'deletions.stale'
                    : 'error.generic'
                ) | t
              }}</span>
              <div>
                <button type="button" class="btn btn-small" (click)="page.load()">
                  {{ 'common.retry' | t }}
                </button>
              </div>
            </div>
          </div>
        }

        @if (page.data(); as d) {
          @if (d.needsAttention) {
            <p class="notice notice-warning">{{ 'deletions.attentionText' | t }}</p>
          }
          <section class="card" [attr.aria-label]="'platform.facts' | t">
            <dl class="facts">
              <div>
                <dt>{{ 'platform.status' | t }}</dt>
                <dd><adm-deletion-state [state]="d.state" [attention]="d.needsAttention" /></dd>
              </div>
              <div>
                <dt>{{ 'deletions.requestedAt' | t }}</dt>
                <dd>{{ date(d.requestedAt) }}</dd>
              </div>
              @if (d.state === 'completed') {
                <div>
                  <dt>{{ 'deletions.completedAt' | t }}</dt>
                  <dd>{{ date(d.completedAt!) }}</dd>
                </div>
              } @else if (d.startedAt) {
                <div>
                  <dt>{{ 'deletions.startedAt' | t }}</dt>
                  <dd>{{ date(d.startedAt) }}</dd>
                </div>
              } @else {
                <div>
                  <dt>{{ 'deletions.eraseAfter' | t }}</dt>
                  <dd>{{ date(d.eraseAfter) }}</dd>
                </div>
              }
              <div>
                <dt>{{ 'deletions.businessId' | t }}</dt>
                <dd class="deletion-id">
                  <bdi dir="ltr">{{ d.businessId }}</bdi>
                </dd>
              </div>
            </dl>
          </section>

          @if (d.state === 'waiting') {
            <p class="muted">{{ 'deletions.waitingText' | t }}</p>
          } @else if (d.state === 'completed') {
            <p class="muted">{{ 'deletions.completedText' | t }}</p>
          } @else {
            <section class="card stack" aria-labelledby="stages-title">
              <div class="stack-tight">
                <h2 id="stages-title">{{ 'deletions.stages' | t }}</h2>
                <p class="muted small">{{ 'deletions.stagesHint' | t }}</p>
              </div>
              <ol class="deletion-stages">
                @for (stage of d.stages; track stage.module) {
                  <li [class]="'deletion-stage deletion-stage-' + tone(stage)">
                    <span class="deletion-mark" aria-hidden="true"></span>
                    <div class="deletion-stage-text">
                      <div class="deletion-stage-title">
                        <strong>{{ moduleName(stage) }}</strong>
                        @if (stage.needsAttention) {
                          <span class="chip chip-error">{{ 'deletions.attention' | t }}</span>
                        }
                      </div>
                      <p class="small">{{ 'deletions.stage.' + stateKey(stage) | t }}</p>
                      @if (stage.check) {
                        <p class="small">{{ 'deletions.check.' + stage.check | t }}</p>
                      }
                      <p class="muted small location-meta">
                        @if (stage.startedAt; as at) {
                          <span>{{ 'deletions.stageStarted' | t: { date: date(at) } }}</span>
                        }
                        @if (stage.completedAt; as at) {
                          <span>{{ 'deletions.stageDone' | t: { date: date(at) } }}</span>
                        }
                        @if (stage.nextAttemptAt; as at) {
                          <span>{{ 'deletions.stageNext' | t: { date: date(at) } }}</span>
                        }
                      </p>
                      @if (stage.totalFailures > 0) {
                        <p class="small">
                          {{ 'deletions.failures' | t: { count: '' + stage.totalFailures } }}
                          @if (stage.lastFailedAt) {
                            {{
                              'deletions.lastFailure'
                                | t: { reason: reason(stage), date: date(stage.lastFailedAt) }
                            }}
                          }
                        </p>
                      }
                    </div>
                  </li>
                }
              </ol>
            </section>
          }
          <p class="muted small deletion-updated">
            {{ 'deletions.updated' | t: { time: time(page.readAt()!) } }}
          </p>
        } @else if (!page.problem()) {
          <p class="muted" role="status">{{ 'common.loading' | t }}</p>
        }
      </div>
    </div>
  `,
})
export class DeletionDetail {
  readonly businessId = input.required<string>();

  private readonly api = inject(PlatformApi);
  private readonly i18n = inject(I18n);
  protected readonly page = new AutoRefresh((refresh) =>
    this.api.deletion(this.businessId(), refresh),
  );

  protected tone(stage: DeletionStage): 'done' | 'active' | 'error' | 'waiting' {
    if (stage.needsAttention) {
      return 'error';
    }
    switch (stage.state) {
      case 'done':
        return 'done';
      case 'running':
      case 'checking':
      case 'retrying':
        return 'active';
      default:
        return 'waiting';
    }
  }

  /** Publishing goes first, after a pause in which work that is already running can finish (doc 07 §7.3). */
  protected stateKey(stage: DeletionStage): string {
    const paused =
      stage.module === 'publishing' &&
      stage.state === 'waiting' &&
      !stage.startedAt &&
      !stage.needsAttention;
    return paused ? 'pause' : stage.state;
  }

  protected moduleName(stage: DeletionStage): string {
    return (STAGE_MODULES as readonly string[]).includes(stage.module)
      ? this.i18n.t(`deletions.module.${stage.module}`)
      : stage.module;
  }

  protected reason(stage: DeletionStage): string {
    const code = stage.lastFailureCode ?? '';
    return this.i18n.t(`deletions.failure.${FAILURE_CODES.includes(code) ? code : 'unexpected'}`);
  }

  protected date(iso: string): string {
    return formatDateTime(iso, this.i18n.lang());
  }

  protected time(at: Date): string {
    return new Intl.DateTimeFormat(this.i18n.lang(), { timeStyle: 'medium' }).format(at);
  }
}
