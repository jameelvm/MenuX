import { Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { TranslatePipe } from '../../core/i18n';
import { PlatformApi, PlatformBusinessList } from '../../core/platform';
import { BusinessStatus } from './business-status';

/** Super Admin: all businesses, to open one and suspend or reactivate it (D8-9). */
@Component({
  selector: 'adm-platform-businesses',
  imports: [BusinessStatus, RouterLink, TranslatePipe],
  template: `
    <div class="page-header">
      <div class="page-header-text">
        <h1>{{ 'platform.title' | t }}</h1>
        <p class="page-lead">{{ 'platform.lead' | t }}</p>
      </div>
    </div>

    <form class="toolbar" role="search" (submit)="$event.preventDefault(); load()">
      <div class="field toolbar-search">
        <label for="platform-search" class="visually-hidden">{{ 'platform.search' | t }}</label>
        <input
          id="platform-search"
          type="search"
          dir="auto"
          maxlength="100"
          [placeholder]="'platform.search' | t"
          [value]="query()"
          (input)="search($event)"
        />
      </div>
    </form>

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
    } @else if (list(); as l) {
      @if (l.items.length === 0) {
        <section class="empty-state">
          <h2>{{ 'platform.empty' | t }}</h2>
        </section>
      } @else {
        <ul class="item-list">
          @for (business of l.items; track business.id) {
            <li>
              <a class="item-row platform-row" [routerLink]="['/platform/businesses', business.id]">
                <span class="item-text">
                  <span class="item-name"
                    ><bdi>{{ business.displayName }}</bdi></span
                  >
                  <span class="muted small"
                    ><bdi dir="ltr">{{ business.slug }}</bdi></span
                  >
                </span>
                <adm-business-status [business]="business" />
              </a>
            </li>
          }
        </ul>
        @if (l.hasMore) {
          <p class="muted load-more">{{ 'platform.more' | t }}</p>
        }
      }
    } @else {
      <p class="muted" role="status">{{ 'common.loading' | t }}</p>
    }
  `,
})
export class BusinessList implements OnInit {
  private readonly api = inject(PlatformApi);

  protected readonly query = signal('');
  protected readonly list = signal<PlatformBusinessList | null>(null);
  protected readonly error = signal(false);
  private timer: ReturnType<typeof setTimeout> | undefined;
  private latest = 0;

  ngOnInit(): Promise<void> {
    return this.load();
  }

  protected search(event: Event): void {
    this.query.set((event.target as HTMLInputElement).value);
    clearTimeout(this.timer);
    this.timer = setTimeout(() => void this.load(), 300);
  }

  protected async load(): Promise<void> {
    clearTimeout(this.timer);
    const turn = ++this.latest;
    const result = await this.api.list(this.query());
    if (turn === this.latest) {
      this.error.set(result.kind !== 'done');
      if (result.kind === 'done') {
        this.list.set(result.value);
      }
    }
  }
}
