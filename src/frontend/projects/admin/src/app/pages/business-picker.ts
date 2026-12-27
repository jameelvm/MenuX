import { HttpErrorResponse } from '@angular/common/http';
import {
  Component,
  ElementRef,
  Injector,
  OnInit,
  afterNextRender,
  computed,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { BusinessStore, BusinessSummary } from '../core/business';
import { I18n, TranslatePipe } from '../core/i18n';
import { MyInvitations } from '../core/my-invitations';
import { WaitingInvitations } from './staff/waiting-invitations';

const BUSINESS_TYPES = ['restaurant', 'cafe', 'hotel', 'shop', 'other'] as const;
const COUNTRIES = ['US', 'AE'] as const;
/** With more businesses than this, the list gets a search box. */
const SEARCH_ABOVE = 8;

/**
 * Choose one of the user's businesses, or create one (self-service signup, product owner 2026-11-23). The
 * form takes the place of the list, so it is never below a long list (product owner, 2026-12-20).
 */
@Component({
  selector: 'adm-business-picker',
  imports: [TranslatePipe, FormsModule, WaitingInvitations],
  template: `
    <div class="narrow">
      <div class="page-header">
        <div class="page-header-text">
          <h1 id="picker-title">
            {{ (creating() ? 'business.create.title' : 'business.title') | t }}
          </h1>
          @if (creating() && canGoBack()) {
            <p class="page-lead">{{ 'business.create.lead' | t }}</p>
          } @else if (businesses.businesses()?.length) {
            <p class="page-lead">{{ 'business.lead' | t }}</p>
          } @else if (invitations.list().length > 0) {
            <p class="page-lead">{{ 'invitations.lead' | t }}</p>
          } @else if (businesses.businesses()) {
            <p class="page-lead">{{ 'business.none' | t }}</p>
          }
        </div>
        @if (businesses.businesses() && !creating()) {
          <button #createButton type="button" class="btn btn-dashed" (click)="startCreate()">
            + {{ 'business.create.title' | t }}
          </button>
        }
      </div>

      <div class="stack">
        @if (!creating()) {
          <adm-waiting-invitations />
        }
        @if (businesses.lostAccess()) {
          <p class="notice notice-warning" role="status">{{ 'business.unavailable' | t }}</p>
        }
        @if (error() && !creating()) {
          <p class="notice notice-error" role="alert">{{ error()! | t }}</p>
        }

        @if (businesses.businesses(); as list) {
          @if (list.length > 0 && !creating()) {
            @if (searchable()) {
              <div class="field">
                <label for="business-search" class="visually-hidden">{{
                  'business.search' | t
                }}</label>
                <input
                  id="business-search"
                  type="search"
                  [placeholder]="'business.search' | t"
                  maxlength="100"
                  [value]="query()"
                  (input)="search($event)"
                />
              </div>
            }
            @if (shown().length === 0) {
              <p class="muted" role="status">
                {{ 'business.noMatch' | t: { query: query().trim() } }}
              </p>
            }
            <ul class="choice-list" [hidden]="shown().length === 0">
              @for (business of shown(); track business.id) {
                <li>
                  <button
                    type="button"
                    class="choice"
                    (click)="choose(business)"
                    [attr.aria-current]="business.id === businesses.selectedId() ? 'true' : null"
                  >
                    <span class="choice-avatar" aria-hidden="true">{{
                      initial(business.displayName)
                    }}</span>
                    <span class="choice-text">
                      <span class="choice-title"
                        ><bdi>{{ business.displayName }}</bdi></span
                      >
                      <span class="choice-sub" dir="ltr">{{ business.slug }}</span>
                    </span>
                    <span
                      class="chip chip-dot"
                      [class.chip-success]="business.status === 'active'"
                      [class.chip-warning]="business.status !== 'active'"
                      >{{ 'business.status.' + business.status | t }}</span
                    >
                    <svg
                      class="icon icon-directional"
                      viewBox="0 0 24 24"
                      fill="none"
                      stroke="currentColor"
                      stroke-width="2"
                      stroke-linecap="round"
                      stroke-linejoin="round"
                      aria-hidden="true"
                    >
                      <path d="M9 6l6 6-6 6" />
                    </svg>
                  </button>
                </li>
              }
            </ul>
          }
        } @else {
          <p role="status" class="muted">{{ 'common.loading' | t }}</p>
        }

        @if (creating()) {
          <form class="card" (ngSubmit)="create()" novalidate aria-labelledby="picker-title">
            @if (error()) {
              <p class="notice notice-error form-notice" role="alert">{{ error()! | t }}</p>
            }
            <div class="form-grid">
              <div class="field">
                <label for="displayName">{{ 'business.create.displayName' | t }}</label>
                <input
                  #nameInput
                  id="displayName"
                  name="displayName"
                  dir="auto"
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
            </div>
            <div class="card-footer">
              @if (canGoBack()) {
                <button type="button" class="btn" (click)="cancelCreate()">
                  {{ 'business.create.cancel' | t }}
                </button>
              }
              <button type="submit" class="btn btn-primary" [disabled]="busy()">
                {{ 'business.create.submit' | t }}
              </button>
            </div>
          </form>
        }
      </div>
    </div>
  `,
})
export class BusinessPicker implements OnInit {
  protected readonly businesses = inject(BusinessStore);
  private readonly router = inject(Router);
  private readonly i18n = inject(I18n);
  private readonly injector = inject(Injector);
  private readonly nameInput = viewChild<ElementRef<HTMLInputElement>>('nameInput');
  private readonly createButton = viewChild<ElementRef<HTMLButtonElement>>('createButton');

  protected readonly businessTypes = BUSINESS_TYPES;
  protected readonly countries = COUNTRIES;
  protected readonly invitations = inject(MyInvitations);
  protected readonly creating = signal(false);
  /** Something to show in place of the create form. */
  protected readonly canGoBack = computed(
    () => !!this.businesses.businesses()?.length || this.invitations.list().length > 0,
  );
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

  protected readonly query = signal('');
  protected readonly searchable = computed(
    () => (this.businesses.businesses()?.length ?? 0) > SEARCH_ABOVE,
  );
  /** Businesses whose name or web address name contains the search text. */
  protected readonly shown = computed(() => {
    const list = this.businesses.businesses() ?? [];
    const query = this.query().trim().toLocaleLowerCase();
    return query
      ? list.filter(
          (b) => b.displayName.toLocaleLowerCase().includes(query) || b.slug.includes(query),
        )
      : list;
  });

  protected search(event: Event): void {
    this.query.set((event.target as HTMLInputElement).value);
  }

  protected startCreate(): void {
    this.error.set(null);
    this.creating.set(true);
    afterNextRender(() => this.nameInput()?.nativeElement.focus(), { injector: this.injector });
  }

  protected cancelCreate(): void {
    this.creating.set(false);
    this.error.set(null);
    this.fieldErrors.set({});
    afterNextRender(() => this.createButton()?.nativeElement.focus(), { injector: this.injector });
  }

  /**
   * The message for a field the API rejected: our translated text for the fields we know (API validation
   * texts are English only), else the server's text isolated in its own direction.
   */
  protected fieldError(field: string): string {
    const key = `business.create.error.${field}`;
    const text = this.i18n.t(key);
    return text !== key ? text : (this.fieldErrors()[field]?.[0] ?? '');
  }

  /** First letter of the business name, in any script, for the avatar tile. */
  protected initial(name: string): string {
    return (Array.from(name.trim())[0] ?? '?').toUpperCase();
  }

  async ngOnInit(): Promise<void> {
    try {
      // Reuse the list the business guard loaded during this navigation; creating a business reloads it.
      const [list] = await Promise.all([
        this.businesses.businesses() ?? this.businesses.loadBusinesses(),
        this.invitations.load(),
      ]);
      this.creating.set(list.length === 0 && this.invitations.list().length === 0);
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
