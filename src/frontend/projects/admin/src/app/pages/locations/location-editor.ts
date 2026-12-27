import { Component, OnInit, computed, inject, input, signal, viewChild } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import { BusinessStore } from '../../core/business';
import { Combobox } from '../../shared/combobox';
import { FieldErrors } from '../../core/catalog';
import { I18n, TranslatePipe } from '../../core/i18n';
import { directionOf, languageName } from '../../core/localized';
import { LOCATION_TYPES, Location, LocationResult, LocationsApi } from '../../core/locations';
import { ClientError } from '../catalog/item-form';
import {
  LocationForm,
  MAX_LOCATION_NAME,
  MAX_PRICE_NOTE,
  browserTimeZone,
  isKnownType,
  suggestSlug,
  timeZones,
  toCreateRequest,
  toLocationForm,
  toUpdateRequest,
  validateLocation,
  zoneGroups,
  zoneOptions,
} from './location-form';
import { LocationListState } from './location-list';
import { DeactivateDialog } from './status-dialog';

/**
 * Add or edit a location (doc 13 D4-8). The slug is chosen once (it appears in guest links) and the
 * currency is the business currency; name, type and time zone can change. Deactivate keeps the location.
 */
@Component({
  selector: 'adm-location-editor',
  imports: [RouterLink, TranslatePipe, DeactivateDialog, Combobox],
  template: `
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
        <p class="notice notice-error" role="alert">{{ 'error.generic' | t }}</p>
      }
      @default {
        <div class="page-header">
          <div class="page-header-text">
            <nav class="breadcrumb" [attr.aria-label]="'a11y.breadcrumb' | t">
              <a routerLink="/locations">{{ 'nav.locations' | t }}</a>
              <span aria-hidden="true">/</span>
              <bdi>{{ location()?.name ?? ('locations.add' | t) }}</bdi>
            </nav>
            <h1>
              <bdi>{{ location()?.name ?? ('locations.newTitle' | t) }}</bdi>
            </h1>
          </div>
          @if (location(); as current) {
            @if (current.status === 'active') {
              <span class="chip chip-success chip-dot">{{ 'locations.status.active' | t }}</span>
            } @else {
              <span class="chip chip-dot">{{ 'locations.status.inactive' | t }}</span>
            }
            <a class="btn" [routerLink]="['/locations', current.id, 'qr-codes']">{{
              'qr.title' | t
            }}</a>
          }
        </div>

        @if (notice(); as n) {
          <p
            class="notice editor-notice"
            [class.notice-error]="n.kind === 'error'"
            [class.notice-success]="n.kind === 'success'"
            [attr.role]="n.kind === 'error' ? 'alert' : 'status'"
            dir="auto"
          >
            {{ n.text }}
          </p>
        }

        @if (!canEdit()) {
          <p class="notice editor-notice">{{ 'access.viewOnly' | t }}</p>
        }
        <form class="card stack" (submit)="$event.preventDefault(); save()" novalidate>
          <fieldset class="form-lock" [disabled]="!canEdit()">
            <div class="form-grid">
              <div class="field">
                <label for="loc-name">{{ 'locations.name' | t }}</label>
                <input
                  id="loc-name"
                  [value]="form.name"
                  (input)="setName(value($event))"
                  dir="auto"
                  [attr.maxlength]="maxName"
                  autocomplete="off"
                  [placeholder]="'locations.namePlaceholder' | t"
                  [attr.aria-invalid]="error('name') ? 'true' : null"
                  aria-describedby="loc-name-error"
                />
                @if (error('name'); as message) {
                  <p id="loc-name-error" class="field-error" dir="auto">{{ message }}</p>
                }
              </div>

              <div class="field">
                <label for="loc-type"
                  >{{ 'locations.type' | t }}
                  <span class="muted small">{{ 'common.optional' | t }}</span></label
                >
                <select id="loc-type" (change)="form.type = value($event)">
                  <option value="" [selected]="form.type === ''">
                    {{ 'locations.type.none' | t }}
                  </option>
                  @for (type of types; track type) {
                    <option [value]="type" [selected]="form.type === type">
                      {{ 'businessType.' + type | t }}
                    </option>
                  }
                  @if (storedUnknownType(); as stored) {
                    <option [value]="stored" [selected]="form.type === stored">{{ stored }}</option>
                  }
                </select>
                @if (storedUnknownType()) {
                  <span class="field-hint">{{ 'locations.typeUnknownHint' | t }}</span>
                }
              </div>

              <div class="field">
                <label for="loc-zone">{{ 'locations.timezone' | t }}</label>
                <adm-combobox
                  inputId="loc-zone"
                  dir="ltr"
                  [groups]="zoneGroups()"
                  [value]="zone()"
                  [invalid]="!!error('timezone')"
                  describedBy="loc-zone-hint"
                  emptyKey="locations.zoneNoMatch"
                  [placeholder]="'locations.zoneSearch' | t"
                  [ariaLabel]="'locations.timezone' | t"
                  (valueChange)="setZone($event)"
                />
                <span id="loc-zone-hint" class="field-hint">
                  {{ (creating() ? 'locations.timezoneHintNew' : 'locations.timezoneHint') | t }}
                </span>
                @if (error('timezone'); as message) {
                  <p class="field-error" dir="auto">{{ message }}</p>
                }
              </div>

              <div class="field">
                <label for="loc-slug">{{ 'locations.slug' | t }}</label>
                @if (creating()) {
                  <input
                    id="loc-slug"
                    dir="ltr"
                    autocomplete="off"
                    spellcheck="false"
                    maxlength="50"
                    [value]="form.slug"
                    (input)="setSlug(value($event))"
                    [attr.aria-invalid]="error('slug') ? 'true' : null"
                    aria-describedby="loc-slug-hint"
                  />
                  <span id="loc-slug-hint" class="field-hint">{{ 'locations.slugHint' | t }}</span>
                  @if (needsLatinSlug()) {
                    <span class="field-hint">{{ 'locations.slugLatin' | t }}</span>
                  }
                } @else {
                  <input
                    id="loc-slug"
                    dir="ltr"
                    [value]="form.slug"
                    readonly
                    aria-describedby="loc-slug-hint"
                  />
                  <span id="loc-slug-hint" class="field-hint">{{ 'locations.slugFixed' | t }}</span>
                }
                @if (error('slug'); as message) {
                  <p class="field-error" dir="auto">{{ message }}</p>
                }
              </div>

              <div class="field">
                <label for="loc-currency">{{ 'locations.currency' | t }}</label>
                <input
                  id="loc-currency"
                  dir="ltr"
                  readonly
                  [value]="currency()"
                  aria-describedby="loc-currency-hint"
                />
                <span id="loc-currency-hint" class="field-hint">{{
                  'locations.currencyHint' | t
                }}</span>
              </div>
            </div>

            <fieldset class="plain-fieldset stack price-display">
              <legend class="field-label">{{ 'locations.prices' | t }}</legend>
              @if (form.tax === '') {
                <p class="notice notice-warning tax-missing">{{ 'locations.taxMissing' | t }}</p>
              }
              <div class="form-grid">
                <div class="field">
                  <label for="loc-tax">{{ 'locations.tax' | t }}</label>
                  <select id="loc-tax" (change)="setTax(value($event))">
                    @for (option of taxOptions; track option) {
                      <option [value]="option" [selected]="form.tax === option">
                        {{ 'locations.tax.' + (option || 'none') | t }}
                      </option>
                    }
                  </select>
                </div>
              </div>
              <div class="form-grid">
                @for (tag of languages(); track tag) {
                  <div class="field" [attr.lang]="tag">
                    <label [for]="'loc-note-' + tag" [attr.lang]="i18n.lang()">
                      {{ 'locations.priceNote' | t: { language: languageLabel(tag) } }}
                      <span class="muted small">{{ 'common.optional' | t }}</span>
                    </label>
                    <textarea
                      [id]="'loc-note-' + tag"
                      rows="2"
                      [dir]="dir(tag)"
                      [value]="form.note[tag]"
                      (input)="form.note[tag] = value($event)"
                      [attr.maxlength]="maxNote"
                      [attr.aria-invalid]="error('priceDisplay.priceNote') ? 'true' : null"
                      aria-describedby="loc-note-hint"
                    ></textarea>
                  </div>
                }
              </div>
              <span id="loc-note-hint" class="field-hint">{{ 'locations.priceNoteHint' | t }}</span>
              @if (error('priceDisplay.priceNote'); as message) {
                <p class="field-error" dir="auto">{{ message }}</p>
              }
            </fieldset>
          </fieldset>
          <div class="card-footer">
            <a class="btn" routerLink="/locations">{{
              (canEdit() ? 'common.cancel' : 'common.back') | t
            }}</a>
            @if (canEdit()) {
              <button type="submit" class="btn btn-primary" [disabled]="busy()">
                {{
                  (busy() ? 'common.saving' : creating() ? 'locations.create' : 'common.save') | t
                }}
              </button>
            }
          </div>
        </form>

        @if (canEdit() && location(); as current) {
          <section class="card" aria-labelledby="loc-status-title">
            <div class="card-header">
              <h2 id="loc-status-title">
                {{
                  (current.status === 'active'
                    ? 'locations.deactivateCardTitle'
                    : 'locations.reactivateCardTitle'
                  ) | t
                }}
              </h2>
            </div>
            <p class="muted">
              {{
                (current.status === 'active'
                  ? 'locations.deactivateCardText'
                  : 'locations.reactivateCardText'
                ) | t
              }}
            </p>
            <div class="card-footer card-footer-start">
              @if (current.status === 'active') {
                <button
                  type="button"
                  class="btn btn-danger-text"
                  [disabled]="busy()"
                  (click)="dialog().open()"
                >
                  {{ 'locations.deactivate' | t }}
                </button>
              } @else {
                <button type="button" class="btn" [disabled]="busy()" (click)="setStatus('active')">
                  {{ 'locations.reactivate' | t }}
                </button>
              }
            </div>
          </section>
          <adm-deactivate-dialog [name]="current.name" (confirmed)="setStatus('inactive')" />
        }
      }
    }
  `,
})
export class LocationEditor implements OnInit {
  /** Route parameter; absent on /locations/new. */
  readonly locationId = input<string>();

  private readonly access = inject(Access);
  /** Without it the form is only shown; the API refuses changes anyway. */
  protected readonly canEdit = computed(() => this.access.can('location.manage'));
  private readonly api = inject(LocationsApi);
  private readonly businesses = inject(BusinessStore);
  private readonly router = inject(Router);
  protected readonly i18n = inject(I18n);
  protected readonly dialog = viewChild.required(DeactivateDialog);

  protected readonly maxName = MAX_LOCATION_NAME;
  protected readonly maxNote = MAX_PRICE_NOTE;
  protected readonly taxOptions = ['', 'included', 'excluded'] as const;
  protected readonly types = LOCATION_TYPES;
  protected readonly zones = timeZones();
  private readonly now = new Date();
  private readonly allZones = zoneOptions(this.zones, this.now);
  /** Zones used by the business's other locations (suggestions only). */
  private readonly usedZones = signal<readonly string[]>([]);
  /** Mirrors form.timezone so the combobox re-renders when it changes. */
  protected readonly zone = signal('');

  protected readonly state = signal<'loading' | 'ready' | 'not-found' | 'failed'>('loading');
  protected readonly location = signal<Location | null>(null);
  protected readonly busy = signal(false);
  protected readonly notice = signal<{ kind: 'error' | 'success'; text: string } | null>(null);
  protected readonly errors = signal<Readonly<Record<string, ClientError>>>({});
  private readonly serverErrors = signal<FieldErrors>({});
  private readonly slugEdited = signal(false);
  private readonly nameText = signal('');

  /** The business's languages, the default one first. */
  protected readonly languages = computed(() => {
    const business = this.businesses.current();
    return business ? [...new Set([business.defaultLanguage, ...business.supportedLanguages])] : [];
  });

  protected form: LocationForm = toLocationForm(null, browserTimeZone(), this.languages());

  protected readonly creating = computed(() => !this.locationId());
  protected readonly zoneGroups = computed(() => {
    const stored = this.location()?.timezone ?? null;
    return zoneGroups(
      this.allZones,
      [browserTimeZone(), ...this.usedZones(), stored ?? ''],
      stored,
      this.now,
    );
  });
  protected readonly currency = computed(
    () => this.location()?.currency ?? this.businesses.current()?.defaultCurrency ?? '',
  );
  /** A stored type the UI doesn't offer: kept as an extra option, never replaced silently. */
  protected readonly storedUnknownType = computed(() => {
    const stored = this.location()?.locationType ?? null;
    return stored && !isKnownType(stored) ? stored : null;
  });
  /** The name has no Latin letters or digits (e.g. Arabic), so no slug can be suggested. */
  protected readonly needsLatinSlug = computed(
    () => this.creating() && this.nameText().trim() !== '' && suggestSlug(this.nameText()) === '',
  );

  async ngOnInit(): Promise<void> {
    this.zone.set(this.form.timezone);
    void this.loadUsedZones();
    const id = this.locationId();
    if (!id) {
      this.state.set('ready');
      return;
    }
    try {
      const location = await this.api.get(id);
      if (!location) {
        this.state.set('not-found');
        return;
      }
      this.load(location);
      this.state.set('ready');
    } catch {
      this.state.set('failed');
    }
  }

  protected value(event: Event): string {
    return (event.target as HTMLInputElement).value;
  }

  protected setZone(zone: string): void {
    this.form.timezone = zone;
    this.zone.set(zone);
    this.errors.update(({ timezone: _, ...rest }) => rest);
  }

  protected setTax(tax: string): void {
    this.form.tax = tax as LocationForm['tax'];
  }

  protected languageLabel(tag: string): string {
    return languageName(tag, this.i18n.lang());
  }

  protected dir(tag: string): 'rtl' | 'ltr' {
    return directionOf(tag);
  }

  protected setName(name: string): void {
    this.form.name = name;
    this.nameText.set(name);
    if (this.creating() && !this.slugEdited()) {
      this.form.slug = suggestSlug(name);
    }
  }

  protected setSlug(slug: string): void {
    this.form.slug = slug;
    this.slugEdited.set(slug !== '');
  }

  /** A client error (translated) or the API's field message (English only; other languages get a general text). */
  protected error(field: string): string | null {
    const client = this.errors()[field];
    if (client) {
      return this.i18n.t(client.key, client.params);
    }
    const server = this.serverErrors()[field]?.[0];
    if (!server) {
      return null;
    }
    return this.i18n.lang() === 'en'
      ? server
      : this.i18n.t(`locations.error.${field}`, {
          max: String(field === 'name' ? MAX_LOCATION_NAME : MAX_PRICE_NOTE),
        });
  }

  protected async save(): Promise<void> {
    const creating = this.creating();
    const errors = validateLocation(
      this.form,
      creating,
      this.zones,
      this.location()?.timezone ?? null,
    );
    this.errors.set(errors);
    this.serverErrors.set({});
    if (Object.keys(errors).length > 0) {
      this.notice.set({ kind: 'error', text: this.i18n.t('form.checkFields') });
      return;
    }
    this.busy.set(true);
    this.notice.set(null);
    const result = creating
      ? await this.api.create(toCreateRequest(this.form))
      : await this.api.update(this.location()!.id, toUpdateRequest(this.form));
    if (creating && result.kind === 'saved') {
      await this.afterCreate(result.value);
      return;
    }
    this.busy.set(false);
    this.handle(result, 'form.saved');
  }

  protected async setStatus(status: 'active' | 'inactive'): Promise<void> {
    const current = this.location();
    if (!current) {
      return;
    }
    this.busy.set(true);
    this.notice.set(null);
    const result = await this.api.setStatus(current.id, status);
    this.busy.set(false);
    this.handle(result, status === 'active' ? 'locations.reactivated' : 'locations.deactivated', {
      name: current.name,
    });
  }

  /**
   * A location-limited administrator may create a location they then can't see (their access lists
   * specific locations). The API answers 404 for it; say so instead of opening an editor that fails.
   */
  private async afterCreate(created: Location): Promise<void> {
    let visible = true;
    try {
      visible = (await this.api.get(created.id)) !== null;
    } catch {
      visible = true;
    }
    const state: LocationListState = { notice: visible ? 'created' : 'createdHidden' };
    await this.router.navigate(['/locations'], { state });
  }

  private handle(
    result: LocationResult,
    successKey: string,
    params?: Record<string, string>,
  ): void {
    switch (result.kind) {
      case 'saved':
        this.load(result.value);
        this.notice.set({ kind: 'success', text: this.i18n.t(successKey, params) });
        return;
      case 'invalid':
        this.serverErrors.set(result.errors);
        this.notice.set({ kind: 'error', text: this.i18n.t('form.checkFields') });
        return;
      case 'conflict':
        this.errors.set({ slug: { key: 'locations.error.slugTaken' } });
        this.notice.set({ kind: 'error', text: this.i18n.t('form.checkFields') });
        return;
      case 'forbidden':
        this.notice.set({ kind: 'error', text: this.i18n.t('error.forbidden') });
        return;
      case 'not-found':
        this.state.set('not-found');
        return;
      default:
        this.notice.set({ kind: 'error', text: this.i18n.t('error.generic') });
    }
  }

  private async loadUsedZones(): Promise<void> {
    try {
      const all = await this.api.list();
      this.usedZones.set(all.filter((l) => l.id !== this.locationId()).map((l) => l.timezone));
    } catch {
      this.usedZones.set([]);
    }
  }

  private load(location: Location): void {
    this.location.set(location);
    this.form = toLocationForm(location, browserTimeZone(), this.languages());
    this.nameText.set(location.name);
    this.zone.set(this.form.timezone);
    this.errors.set({});
    this.serverErrors.set({});
  }
}
