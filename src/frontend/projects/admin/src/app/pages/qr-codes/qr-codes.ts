import { Component, OnInit, computed, inject, input, signal, viewChild } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import { BusinessStore } from '../../core/business';
import { I18n, TranslatePipe } from '../../core/i18n';
import { Location, LocationsApi } from '../../core/locations';
import { QrCode, QrCodesApi } from '../../core/qr-codes';
import { ConfirmDialog } from '../../shared/confirm-dialog';
import { formatDateTime, isolate } from '../menus/publish-text';
import { QrCreateDialog } from './qr-create-dialog';
import { isLocalAddress, refusalText } from './qr-text';
import { QrViewDialog } from './qr-view-dialog';

/** A location's QR codes (slice 6f; ADR-11, D6-20): list, create, view, download, print, revoke for good. */
@Component({
  selector: 'adm-qr-codes',
  imports: [RouterLink, TranslatePipe, ConfirmDialog, QrCreateDialog, QrViewDialog],
  template: `
    <div class="no-print">
      @switch (state()) {
        @case ('loading') {
          <p class="muted" role="status">{{ 'common.loading' | t }}</p>
        }
        @case ('not-found') {
          <section class="empty-state">
            <h2>{{ 'locations.notFound' | t }}</h2>
            <p>{{ 'locations.notFoundText' | t }}</p>
            <a class="btn btn-small" routerLink="/locations">{{ 'locations.back' | t }}</a>
          </section>
        }
        @case ('failed') {
          <div class="notice notice-error" role="alert">
            <span>{{ 'error.generic' | t }}</span>
            <button type="button" class="btn btn-small" (click)="load()">
              {{ 'common.retry' | t }}
            </button>
          </div>
        }
        @default {
          <div class="page-header">
            <div class="page-header-text">
              <nav class="breadcrumb" [attr.aria-label]="'a11y.breadcrumb' | t">
                <a routerLink="/locations">{{ 'nav.locations' | t }}</a>
                <span aria-hidden="true">/</span>
                <a [routerLink]="['/locations', locationId()]"
                  ><bdi>{{ location()?.name }}</bdi></a
                >
                <span aria-hidden="true">/</span>
                <span>{{ 'qr.title' | t }}</span>
              </nav>
              <h1>{{ 'qr.title' | t }}</h1>
              <p class="page-lead">{{ 'qr.lead' | t }}</p>
            </div>
            @if (access.can('qr.manage')) {
              <button type="button" class="btn btn-primary" (click)="createDialog().open()">
                + {{ 'qr.create' | t }}
              </button>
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
              {{ n.text }}
            </p>
          }
          @if (location()?.status === 'inactive') {
            <p class="notice editor-notice">{{ 'qr.locationInactive' | t }}</p>
          }
          @if (hasLocalAddress()) {
            <p class="notice notice-warning editor-notice">{{ 'qr.testAddress' | t }}</p>
          }

          @if (codes().length === 0) {
            <section class="empty-state">
              <h2>{{ 'qr.emptyTitle' | t }}</h2>
              @if (access.can('qr.manage')) {
                <p>{{ 'qr.emptyText' | t }}</p>
              }
            </section>
          } @else if (active().length === 0) {
            <p class="muted">{{ 'qr.noActive' | t }}</p>
          } @else {
            <ul class="item-list">
              @for (code of active(); track code.code) {
                <li class="qr-row">
                  <div class="item-text qr-main">
                    <h2 class="item-name">
                      <bdi>{{ code.name }}</bdi>
                    </h2>
                    <span class="muted small">{{
                      'qr.created' | t: { date: date(code.createdAt) }
                    }}</span>
                    <span class="qr-address small" dir="ltr">{{ code.url }}</span>
                  </div>
                  <span class="chip chip-success chip-dot">{{ 'qr.status.active' | t }}</span>
                  <div class="row qr-actions">
                    <button
                      type="button"
                      class="btn btn-small btn-quiet"
                      (click)="copy(code)"
                      [attr.aria-label]="'qr.copyNamed' | t: { name: code.name }"
                    >
                      {{ (copied() === code.code ? 'qr.copied' : 'qr.copy') | t }}
                    </button>
                    <button
                      type="button"
                      class="btn btn-small"
                      (click)="viewDialog().open(code)"
                      [attr.aria-label]="'qr.viewNamed' | t: { name: code.name }"
                    >
                      {{ 'qr.view' | t }}
                    </button>
                    @if (access.can('qr.manage')) {
                      <button
                        type="button"
                        class="btn btn-small btn-quiet btn-danger-text"
                        [disabled]="busy()"
                        (click)="askRevoke(code)"
                        [attr.aria-label]="'qr.revokeNamed' | t: { name: code.name }"
                      >
                        {{ 'qr.revoke' | t }}
                      </button>
                    }
                  </div>
                </li>
              }
            </ul>
          }
          <span class="visually-hidden" role="status">{{ copied() ? ('qr.copied' | t) : '' }}</span>

          @if (revoked().length > 0) {
            <details class="details qr-revoked">
              <summary>
                {{ 'qr.revokedGroup' | t: { count: '' + revoked().length } }}
              </summary>
              <ul class="item-list details-body">
                @for (code of revoked(); track code.code) {
                  <li class="qr-row">
                    <div class="item-text qr-main">
                      <span class="item-name"
                        ><bdi>{{ code.name }}</bdi></span
                      >
                      <span class="muted small">{{
                        'qr.revokedOn' | t: { date: date(code.revokedAt ?? code.createdAt) }
                      }}</span>
                    </div>
                    <span class="chip chip-dot">{{ 'qr.status.revoked' | t }}</span>
                  </li>
                }
              </ul>
            </details>
          }
        }
      }

      <adm-qr-create-dialog [locationId]="locationId()" (created)="onCreated($event)" />
      <adm-confirm-dialog
        [title]="'qr.revokeTitle' | t: { name: isolated(pending()) }"
        [action]="'qr.revokeAction' | t"
        [danger]="true"
        (confirmed)="revoke()"
      >
        <p>{{ 'qr.revokeText' | t }}</p>
      </adm-confirm-dialog>
    </div>

    <adm-qr-view-dialog
      [businessName]="businesses.current()?.displayName ?? ''"
      [countryCode]="businesses.current()?.countryCode"
      [locationName]="location()?.name ?? ''"
      [locationSlug]="location()?.slug ?? ''"
      (revoked)="onRevokedElsewhere($event)"
    />
  `,
})
export class QrCodes implements OnInit {
  /** Route parameter. */
  readonly locationId = input.required<string>();

  protected readonly access = inject(Access);
  private readonly api = inject(QrCodesApi);
  private readonly locations = inject(LocationsApi);
  private readonly i18n = inject(I18n);
  protected readonly businesses = inject(BusinessStore);
  protected readonly createDialog = viewChild.required(QrCreateDialog);
  protected readonly viewDialog = viewChild.required(QrViewDialog);
  private readonly revokeDialog = viewChild.required(ConfirmDialog);

  protected readonly state = signal<'loading' | 'ready' | 'not-found' | 'failed'>('loading');
  protected readonly location = signal<Location | null>(null);
  protected readonly codes = signal<readonly QrCode[]>([]);
  protected readonly busy = signal(false);
  protected readonly pending = signal<QrCode | null>(null);
  protected readonly copied = signal<string | null>(null);
  protected readonly notice = signal<{
    kind: 'error' | 'success' | 'warning';
    text: string;
  } | null>(null);

  protected readonly active = computed(() => this.codes().filter((c) => c.status === 'ACTIVE'));
  protected readonly revoked = computed(() => this.codes().filter((c) => c.status !== 'ACTIVE'));
  protected readonly hasLocalAddress = computed(() =>
    this.active().some((c) => isLocalAddress(c.url)),
  );

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    try {
      const location = await this.locations.get(this.locationId());
      if (!location) {
        this.state.set('not-found');
        return;
      }
      this.codes.set(await this.api.list(location.id));
      this.location.set(location);
      this.state.set('ready');
    } catch {
      this.state.set('failed');
    }
  }

  protected date(iso: string): string {
    return formatDateTime(iso, this.i18n.lang());
  }

  protected isolated(code: QrCode | null): string {
    return isolate(code?.name ?? '');
  }

  protected async copy(code: QrCode): Promise<void> {
    try {
      await navigator.clipboard.writeText(code.url);
      this.copied.set(code.code);
    } catch {
      this.copied.set(null);
      this.notice.set({ kind: 'error', text: this.i18n.t('qr.copyFailed') });
    }
  }

  protected onCreated(code: QrCode): void {
    // A repeated request answers with the code it created the first time.
    this.codes.update((all) => [code, ...all.filter((c) => c.code !== code.code)]);
    this.say('success', 'qr.createdNotice', code);
  }

  protected askRevoke(code: QrCode): void {
    this.pending.set(code);
    this.revokeDialog().open();
  }

  protected async revoke(): Promise<void> {
    const code = this.pending();
    if (!code || this.busy()) {
      return;
    }
    this.busy.set(true);
    this.notice.set(null);
    const result = await this.api.revoke(code.code);
    this.busy.set(false);
    if (result.kind === 'done') {
      this.codes.update((all) => all.map((c) => (c.code === code.code ? result.value : c)));
      this.say('success', 'qr.revokedNotice', code);
      return;
    }
    this.notice.set({
      kind: 'error',
      text:
        result.kind === 'unknown'
          ? this.i18n.t('qr.revokeUnknown')
          : refusalText(result, this.i18n),
    });
  }

  protected async onRevokedElsewhere(code: QrCode): Promise<void> {
    this.say('warning', 'qr.revokedElsewhere', code);
    try {
      this.codes.set(await this.api.list(this.locationId()));
    } catch {
      this.codes.update((all) =>
        all.map((c) => (c.code === code.code ? { ...c, status: 'REVOKED' as const } : c)),
      );
    }
  }

  private say(kind: 'success' | 'warning', key: string, code: QrCode): void {
    this.notice.set({ kind, text: this.i18n.t(key, { name: isolate(code.name) }) });
  }
}
