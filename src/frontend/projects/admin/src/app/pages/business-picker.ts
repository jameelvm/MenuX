import { HttpErrorResponse } from '@angular/common/http';
import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { BusinessStore, BusinessSummary } from '../core/business';
import { I18n, TranslatePipe } from '../core/i18n';

const BUSINESS_TYPES = ['restaurant', 'cafe', 'hotel', 'shop', 'other'] as const;
const COUNTRIES = ['US', 'AE'] as const;

/** Choose one of the user's businesses, or create one (self-service signup, product owner 2026-11-23). */
@Component({
  selector: 'adm-business-picker',
  imports: [TranslatePipe, FormsModule],
  template: `
    <section class="stack narrow">
      <h1>{{ 'business.title' | t }}</h1>
      @if (businesses.lostAccess()) {
        <p class="notice notice-warning" role="status">{{ 'business.unavailable' | t }}</p>
      }

      @if (businesses.businesses(); as list) {
        @if (list.length > 0) {
          <p>{{ 'business.lead' | t }}</p>
          <ul class="choice-list">
            @for (business of list; track business.id) {
              <li>
                <button
                  type="button"
                  class="choice"
                  (click)="choose(business)"
                  [attr.aria-current]="business.id === businesses.selectedId() ? 'true' : null"
                >
                  <span class="choice-title"
                    ><bdi>{{ business.displayName }}</bdi></span
                  >
                  <span class="badge" [class.badge-muted]="business.status !== 'active'">{{
                    'business.status.' + business.status | t
                  }}</span>
                  <span class="icon-directional" aria-hidden="true">›</span>
                </button>
              </li>
            }
          </ul>
        } @else {
          <p>{{ 'business.none' | t }}</p>
        }
      } @else {
        <p role="status">{{ 'common.loading' | t }}</p>
      }

      @if (error()) {
        <p class="notice notice-error" role="alert">{{ error()! | t }}</p>
      }

      @if (creating()) {
        <form class="card stack" (ngSubmit)="create()" novalidate>
          <h2>{{ 'business.create.title' | t }}</h2>
          <div class="field">
            <label for="displayName">{{ 'business.create.displayName' | t }}</label>
            <input
              id="displayName"
              name="displayName"
              [(ngModel)]="form.displayName"
              (ngModelChange)="suggestSlug()"
              required
              maxlength="100"
              [attr.aria-invalid]="fieldErrors()['displayName'] ? 'true' : null"
            />
            @if (fieldErrors()['displayName']) {
              <p class="field-error" dir="auto">{{ fieldError('displayName') }}</p>
            }
          </div>
          <div class="field">
            <label for="slug">{{ 'business.create.slug' | t }}</label>
            <input
              id="slug"
              name="slug"
              dir="ltr"
              [(ngModel)]="form.slug"
              (ngModelChange)="slugEdited = true"
              required
              maxlength="50"
              aria-describedby="slug-hint"
              [attr.aria-invalid]="fieldErrors()['slug'] ? 'true' : null"
            />
            <p id="slug-hint" class="field-hint">{{ 'business.create.slugHint' | t }}</p>
            @if (fieldErrors()['slug']) {
              <p class="field-error" dir="auto">{{ fieldError('slug') }}</p>
            }
          </div>
          <div class="field">
            <label for="businessType">{{ 'business.create.businessType' | t }}</label>
            <select id="businessType" name="businessType" [(ngModel)]="form.businessType">
              @for (type of businessTypes; track type) {
                <option [value]="type">{{ 'businessType.' + type | t }}</option>
              }
            </select>
          </div>
          <div class="field">
            <label for="countryCode">{{ 'business.create.country' | t }}</label>
            <select id="countryCode" name="countryCode" [(ngModel)]="form.countryCode">
              @for (country of countries; track country) {
                <option [value]="country">{{ 'country.' + country | t }}</option>
              }
            </select>
          </div>
          <div class="row">
            <button type="submit" class="btn btn-primary" [disabled]="busy()">
              {{ 'business.create.submit' | t }}
            </button>
            <button type="button" class="btn btn-quiet" (click)="creating.set(false)">
              {{ 'business.create.cancel' | t }}
            </button>
          </div>
        </form>
      } @else {
        <div>
          <button type="button" class="btn" (click)="creating.set(true)">
            {{ 'business.create.title' | t }}
          </button>
        </div>
      }
    </section>
  `,
})
export class BusinessPicker implements OnInit {
  protected readonly businesses = inject(BusinessStore);
  private readonly router = inject(Router);
  private readonly i18n = inject(I18n);

  protected readonly businessTypes = BUSINESS_TYPES;
  protected readonly countries = COUNTRIES;
  protected readonly creating = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly fieldErrors = signal<Readonly<Record<string, readonly string[]>>>({});
  protected readonly form = {
    displayName: '',
    slug: '',
    businessType: 'restaurant',
    countryCode: 'US',
  };
  protected slugEdited = false;

  /**
   * The message for a field the API rejected: our translated text for the fields we know (API validation
   * texts are English only), else the server's text isolated in its own direction.
   */
  protected fieldError(field: string): string {
    const key = `business.create.error.${field}`;
    const text = this.i18n.t(key);
    return text !== key ? text : (this.fieldErrors()[field]?.[0] ?? '');
  }

  async ngOnInit(): Promise<void> {
    try {
      // Reuse the list the business guard loaded during this navigation; creating a business reloads it.
      const list = this.businesses.businesses() ?? (await this.businesses.loadBusinesses());
      this.creating.set(list.length === 0);
    } catch {
      this.error.set('error.generic');
    }
  }

  protected async choose(business: BusinessSummary): Promise<void> {
    this.error.set(null);
    if (await this.businesses.select(business.id)) {
      await this.router.navigate(['/home']);
    }
  }

  /** Proposes a web address name from the business name until the user edits it (Latin letters only). */
  protected suggestSlug(): void {
    if (this.slugEdited) {
      return;
    }

    this.form.slug = this.form.displayName
      .normalize('NFKD')
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, '-')
      .replace(/^-+|-+$/g, '')
      .slice(0, 50);
  }

  protected async create(): Promise<void> {
    this.busy.set(true);
    this.error.set(null);
    this.fieldErrors.set({});
    try {
      await this.businesses.create({
        ...this.form,
        displayName: this.form.displayName.trim(),
        slug: this.form.slug.trim(),
      });
      await this.router.navigate(['/home']);
    } catch (error: unknown) {
      if (error instanceof HttpErrorResponse && error.status === 400) {
        this.fieldErrors.set((error.error?.errors as Record<string, string[]>) ?? {});
        this.error.set('business.create.failed');
      } else if (error instanceof HttpErrorResponse && error.status === 409) {
        this.fieldErrors.set({});
        this.error.set('business.create.taken');
      } else {
        this.error.set('error.generic');
      }
    } finally {
      this.busy.set(false);
    }
  }
}
