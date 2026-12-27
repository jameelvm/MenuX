import { Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { I18n, TranslatePipe } from '../../core/i18n';
import { DeletionRow, PlatformApi } from '../../core/platform';
import { formatDateTime } from '../menus/publish-text';
import { AutoRefresh } from './auto-refresh';
import { DeletionState } from './deletion-state';

/** Super Admin: the progress of every business deletion, read-only (D8-7). */
@Component({
  selector: 'adm-platform-deletions',
  imports: [DeletionState, RouterLink, TranslatePipe],
  template: `
    <div class="page-header">
      <div class="page-header-text">
        <h1>{{ 'deletions.title' | t }}</h1>
        <p class="page-lead">{{ 'deletions.lead' | t }}</p>
      </div>
    </div>

    @if (page.problem()) {
      <div class="notice notice-error deletion-notice" role="alert">
        <div class="stack-tight">
          <span>{{ (page.data() ? 'deletions.stale' : 'error.generic') | t }}</span>
          <div>
            <button type="button" class="btn btn-small" (click)="page.load()">
              {{ 'common.retry' | t }}
            </button>
          </div>
        </div>
      </div>
    }

    @if (page.data(); as list) {
      @if (list.items.length === 0) {
        <section class="empty-state">
          <h2>{{ 'deletions.empty' | t }}</h2>
          <p>{{ 'deletions.emptyText' | t }}</p>
        </section>
      } @else {
        <ul class="item-list">
          @for (row of list.items; track row.businessId) {
            <li>
              <a
                class="item-row platform-row"
                [routerLink]="['/platform/deletions', row.businessId]"
              >
                <span class="item-text">
                  @if (row.name) {
                    <span class="item-name"
                      ><bdi>{{ row.name }}</bdi></span
                    >
                  } @else {
                    <span class="item-name">{{ 'deletions.erasedBusiness' | t }}</span>
                    <span class="muted small deletion-id"
                      ><bdi dir="ltr">{{ row.businessId }}</bdi></span
                    >
                  }
                  <span class="muted small">{{ summary(row) }}</span>
                </span>
                <adm-deletion-state [state]="row.state" [attention]="row.needsAttention" />
              </a>
            </li>
          }
        </ul>
        @if (list.hasMore) {
          <p class="muted load-more">{{ 'deletions.more' | t }}</p>
        }
      }
      <p class="muted small deletion-updated">
        {{ 'deletions.updated' | t: { time: time(page.readAt()!) } }}
      </p>
    } @else if (!page.problem()) {
      <p class="muted" role="status">{{ 'common.loading' | t }}</p>
    }
  `,
})
export class DeletionList {
  private readonly api = inject(PlatformApi);
  private readonly i18n = inject(I18n);
  protected readonly page = new AutoRefresh((refresh) => this.api.deletions(refresh));

  protected summary(row: DeletionRow): string {
    const date = (iso: string) => formatDateTime(iso, this.i18n.lang());
    switch (row.state) {
      case 'waiting':
        return this.i18n.t('deletions.summary.waiting', { date: date(row.eraseAfter) });
      case 'completed':
        return this.i18n.t('deletions.summary.completed', { date: date(row.completedAt!) });
      default:
        return this.i18n.t('deletions.summary.erasing', {
          done: String(row.stagesDone),
          total: String(row.stagesTotal),
        });
    }
  }

  protected time(at: Date): string {
    return new Intl.DateTimeFormat(this.i18n.lang(), { timeStyle: 'medium' }).format(at);
  }
}
