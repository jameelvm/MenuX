import { Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { BusinessStore } from '../../core/business';
import { BusinessDataApi, BusinessExport, Refusal } from '../../core/business-data';
import { I18n, TranslatePipe } from '../../core/i18n';
import { formatDateTime } from '../menus/publish-text';
import { formatSize } from './file-size';

/** While an export is being prepared, its state is read again after this time. */
export const EXPORT_CHECK_MS = 4000;

/**
 * "Export data" (D8-2, D8-3): one ZIP with the business's data and original photos, prepared in the
 * background. Each download asks for a new link, so an old link never matters to the owner.
 */
@Component({
  selector: 'adm-export-data',
  imports: [TranslatePipe],
  template: `
    <div class="narrow">
      <div class="page-header">
        <div class="page-header-text">
          <h1>{{ 'export.title' | t }}</h1>
          <p class="page-lead">{{ 'export.lead' | t }}</p>
        </div>
      </div>

      <div class="stack">
        @if (problem(); as p) {
          <div class="notice notice-error" role="alert">
            <div class="stack-tight">
              <span>{{ 'export.problem.' + p | t }}</span>
              @if (p === 'load') {
                <div>
                  <button type="button" class="btn btn-small" (click)="load()">
                    {{ 'common.retry' | t }}
                  </button>
                </div>
              }
            </div>
          </div>
        }

        @if (loading()) {
          <p class="muted" role="status">{{ 'common.loading' | t }}</p>
        } @else if (exports()) {
          <section class="card stack" aria-labelledby="export-contents">
            <h2 id="export-contents">{{ 'export.contents' | t }}</h2>
            <ul class="data-points">
              <li>{{ 'export.contents.menus' | t }}</li>
              <li>{{ 'export.contents.photos' | t }}</li>
              <li>{{ 'export.contents.business' | t }}</li>
              <li>{{ 'export.contents.staff' | t }}</li>
            </ul>

            <div role="status">
              @if (preparing(); as e) {
                <div class="data-state">
                  <strong>{{ 'export.preparing' | t }}</strong>
                  <p class="muted">
                    {{ 'export.preparingText' | t: { date: date(e.requestedAt) } }}
                  </p>
                </div>
              } @else if (failed()) {
                <p class="notice notice-error">{{ 'export.failed' | t }}</p>
              }
            </div>

            @if (ready(); as e) {
              <div class="data-state data-state-ready">
                <div class="grow">
                  <strong>{{ 'export.ready' | t }}</strong>
                  <p class="muted">
                    {{ 'export.madeOn' | t: { date: date(e.completedAt!), size: size(e) } }}
                  </p>
                  <p class="muted">
                    {{ 'export.availableUntil' | t: { date: date(e.expiresAt!) } }}
                  </p>
                </div>
                <button
                  type="button"
                  class="btn btn-primary"
                  [disabled]="busy()"
                  (click)="download(e)"
                >
                  {{ 'export.download' | t }}
                </button>
              </div>
            }

            @if (!preparing()) {
              <div>
                <button
                  type="button"
                  class="btn"
                  [class.btn-primary]="!ready()"
                  [disabled]="busy()"
                  (click)="prepare()"
                >
                  {{ (ready() || failed() ? 'export.prepareNew' : 'export.prepare') | t }}
                </button>
              </div>
            }
          </section>
        }
      </div>
    </div>
  `,
})
export class ExportData implements OnInit {
  private readonly api = inject(BusinessDataApi);
  private readonly businesses = inject(BusinessStore);
  private readonly i18n = inject(I18n);

  protected readonly exports = signal<readonly BusinessExport[] | null>(null);
  protected readonly loading = signal(true);
  protected readonly busy = signal(false);
  protected readonly problem = signal<Refusal | 'load' | null>(null);

  private readonly newest = computed(() => this.exports()?.[0] ?? null);
  protected readonly preparing = computed(() => {
    const e = this.newest();
    return e?.status === 'pending' || e?.status === 'running' ? e : null;
  });
  protected readonly failed = computed(() => this.newest()?.status === 'failed');
  /** An earlier file stays available while a new one is being prepared. */
  protected readonly ready = computed(
    () => this.exports()?.find((e) => e.status === 'ready') ?? null,
  );

  private timer: ReturnType<typeof setTimeout> | undefined;
  private destroyed = false;

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      this.destroyed = true;
      clearTimeout(this.timer);
    });
  }

  ngOnInit(): Promise<void> {
    return this.load();
  }

  protected async load(): Promise<void> {
    this.loading.set(true);
    this.problem.set(null);
    await this.read();
    this.loading.set(false);
  }

  protected async prepare(): Promise<void> {
    this.busy.set(true);
    this.problem.set(null);
    const result = await this.api.requestExport();
    this.busy.set(false);
    if (result.kind === 'done') {
      const started = result.value;
      this.exports.update((all) => [started, ...(all ?? []).filter((e) => e.id !== started.id)]);
      this.checkLater();
    } else {
      this.refused(result.kind);
    }
  }

  protected async download(file: BusinessExport): Promise<void> {
    this.busy.set(true);
    this.problem.set(null);
    const result = await this.api.exportLink(file.id);
    this.busy.set(false);
    if (result.kind === 'done') {
      this.api.download(result.value);
      return;
    }
    this.refused(result.kind);
    if (result.kind === 'gone') {
      await this.read(); // the file is gone: offer a new one
    }
  }

  protected date(iso: string): string {
    return formatDateTime(iso, this.i18n.lang());
  }

  protected size(file: BusinessExport): string {
    return formatSize(file.sizeBytes ?? 0, this.i18n.lang());
  }

  private async read(): Promise<void> {
    const result = await this.api.exports();
    if (result.kind === 'done') {
      this.exports.set(result.value);
    } else if (result.kind === 'forbidden' || result.kind === 'erasing') {
      this.exports.set(null);
      this.refused(result.kind);
      return;
    } else if (!this.exports()) {
      this.problem.set('load');
      return;
    }
    // A failed check while waiting is not shown; the next one follows.
    if (this.preparing()) {
      this.checkLater();
    }
  }

  private checkLater(): void {
    clearTimeout(this.timer);
    if (!this.destroyed) {
      this.timer = setTimeout(() => void this.read(), EXPORT_CHECK_MS);
    }
  }

  private refused(kind: Refusal): void {
    this.problem.set(kind);
    if (kind === 'erasing') {
      void this.businesses.refresh();
    }
  }
}
