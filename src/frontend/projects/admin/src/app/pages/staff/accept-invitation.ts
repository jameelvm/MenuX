import { Location as BrowserLocation } from '@angular/common';
import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router } from '@angular/router';
import { BusinessStore } from '../../core/business';
import { I18n, TranslatePipe } from '../../core/i18n';
import { Session } from '../../core/session';
import { InvitationDetails, StaffApi, StaffRefusal, isRole } from '../../core/staff';
import { AppFooter } from '../../shell/app-footer';
import { LanguageToggle } from '../../shell/language-toggle';
import { isolate } from '../menus/publish-text';

const STORAGE_KEY = 'menux.admin.invitation';
/** The address of this page, without the code. */
const PAGE = '/invitation';

/**
 * The page behind the link of an invitation email (D8-8), also for someone without an account. The secret code comes
 * after the `#`, so it never reaches a server log; it leaves the address at once and is kept for this tab only, so it
 * survives signing in. Only the Accept button joins the business.
 */
@Component({
  selector: 'adm-accept-invitation',
  imports: [TranslatePipe, LanguageToggle, AppFooter],
  host: { class: 'app-frame' },
  template: `
    <main class="auth">
      <div class="auth-card">
        <div class="auth-top">
          <span class="brand">
            <span class="brand-mark" aria-hidden="true">M</span>
            <span lang="en" dir="ltr">{{ 'app.name' | t }}</span>
          </span>
          <adm-language-toggle />
        </div>

        @if (view(); as v) {
          <div class="stack-tight">
            <h1>{{ 'accept.title' | t: { business: isolate(v.businessName) } }}</h1>
            <p class="page-lead">
              @if (v.alreadyAccepted) {
                {{ 'accept.already' | t }}
              } @else if (v.invitedBy) {
                {{ 'accept.by' | t: { name: isolate(v.invitedBy) } }}
              }
            </p>
          </div>
          <dl class="accept-facts">
            <div>
              <dt>{{ 'staff.role' | t }}</dt>
              <dd>
                {{ roleName() }}
                @if (roleCan(); as can) {
                  <span class="muted small">{{ can }}</span>
                }
              </dd>
            </div>
            <div>
              <dt>{{ 'staff.locations' | t }}</dt>
              <dd>{{ places() }}</dd>
            </div>
            <div>
              <dt>{{ 'accept.signedInAs' | t }}</dt>
              <dd>
                <bdi>{{ session.me()?.email }}</bdi>
              </dd>
            </div>
          </dl>
          @if (problem(); as p) {
            <p class="notice notice-error" role="alert">{{ 'accept.problem.' + p | t }}</p>
          }
          @if (v.alreadyAccepted) {
            <button type="button" class="btn btn-primary btn-block" (click)="open(v)">
              {{ 'accept.open' | t }}
            </button>
          } @else {
            <button
              type="button"
              class="btn btn-primary btn-block"
              [disabled]="busy()"
              (click)="accept()"
            >
              {{ (busy() ? 'accept.joining' : 'accept.button') | t }}
            </button>
          }
        } @else {
          <h1>{{ 'accept.heading' | t }}</h1>
          @switch (step()) {
            @case ('loading') {
              <p class="muted" role="status">{{ 'common.loading' | t }}</p>
            }
            @case ('signed-out') {
              <p class="page-lead">{{ 'accept.signInText' | t }}</p>
              <button
                type="button"
                class="btn btn-primary btn-block"
                (click)="session.signIn(page)"
              >
                {{ 'accept.signIn' | t }}
              </button>
              <p class="muted small">{{ 'accept.newAccountNote' | t }}</p>
            }
            @case ('no-account') {
              <p class="notice notice-warning" role="alert">{{ 'signin.noAccount' | t }}</p>
              <button type="button" class="btn btn-block" (click)="session.signOut()">
                {{ 'user.signOut' | t }}
              </button>
            }
            @case ('other-person') {
              <p class="notice notice-warning" role="alert">
                {{ 'accept.otherPerson' | t: { email: isolate(session.me()?.email ?? '') } }}
              </p>
              <button type="button" class="btn btn-primary btn-block" (click)="session.signOut()">
                {{ 'user.signOut' | t }}
              </button>
            }
            @case ('failed') {
              <p class="notice notice-error" role="alert">{{ 'accept.problem.failed' | t }}</p>
              <button type="button" class="btn btn-primary btn-block" (click)="load(true)">
                {{ 'common.retry' | t }}
              </button>
            }
            @default {
              <p class="notice notice-warning" role="alert">
                {{ 'accept.problem.' + step() | t }}
              </p>
              <a class="btn btn-block" href="/">{{ 'accept.toMenux' | t }}</a>
            }
          }
        }
      </div>
    </main>
    <adm-footer />
  `,
})
export class AcceptInvitation {
  protected readonly session = inject(Session);
  private readonly api = inject(StaffApi);
  private readonly businesses = inject(BusinessStore);
  private readonly router = inject(Router);
  private readonly address = inject(BrowserLocation);
  private readonly i18n = inject(I18n);
  private readonly fragment = toSignal(inject(ActivatedRoute).fragment);

  protected readonly page = PAGE;
  protected readonly isolate = isolate;
  protected readonly step = signal<
    'loading' | 'signed-out' | 'no-account' | 'no-link' | StaffRefusal
  >('loading');
  protected readonly view = signal<InvitationDetails | null>(null);
  protected readonly problem = signal<StaffRefusal | null>(null);
  protected readonly busy = signal(false);
  private token: string | null = null;

  protected readonly roleName = computed(() => {
    const key = this.view()?.roleKey ?? '';
    return isRole(key) ? this.i18n.t(`role.${key}`) : key;
  });
  protected readonly roleCan = computed(() => {
    const key = this.view()?.roleKey ?? '';
    return isRole(key) ? this.i18n.t(`role.${key}.can`) : null;
  });
  protected readonly places = computed(() => {
    const names = this.view()?.locations ?? [];
    return names.length === 0
      ? this.i18n.t('staff.allLocations')
      : new Intl.ListFormat(this.i18n.lang(), { type: 'conjunction' }).format(names.map(isolate));
  });

  constructor() {
    // Also runs when a second link is opened in the same tab: only the part after the # changes then.
    effect(() => {
      const code = this.fragment();
      untracked(() => {
        if (code) {
          store(code);
          this.address.replaceState(PAGE);
        }
        this.token = code || stored();
        void this.load();
      });
    });
  }

  protected async load(refresh = false): Promise<void> {
    const token = this.token;
    this.view.set(null);
    this.problem.set(null);
    this.step.set('loading');
    if (!token) {
      this.step.set('no-link');
      return;
    }
    const session = await this.session.load(refresh);
    if (session !== 'signed-in') {
      this.step.set(session === 'signed-out' || session === 'no-account' ? session : 'failed');
      return;
    }
    const result = await this.api.view(token);
    if (token !== this.token) {
      return; // another link was opened meanwhile
    }
    if (result.kind === 'done') {
      this.view.set(result.value);
    } else {
      this.refused(result.kind);
    }
  }

  protected async accept(): Promise<void> {
    const token = this.token;
    if (!token || this.busy()) {
      return;
    }
    this.busy.set(true);
    this.problem.set(null);
    const result = await this.api.accept(token);
    if (result.kind === 'done') {
      await this.open(result.value);
    } else if (result.kind === 'failed' && this.session.state() === 'signed-in') {
      this.problem.set('failed'); // trying again is safe: a second accept changes nothing
    } else {
      this.view.set(null);
      this.refused(result.kind);
    }
    this.busy.set(false);
  }

  protected async open(invitation: InvitationDetails): Promise<void> {
    store(null);
    this.businesses.businesses.set(null); // the list was read before joining
    try {
      await this.businesses.select(invitation.tenantId);
    } catch {
      // The home page loads the business again or offers the list.
    }
    await this.router.navigateByUrl('/home');
  }

  private refused(refusal: StaffRefusal): void {
    this.step.set(this.session.state() === 'signed-out' ? 'signed-out' : refusal);
    if (['expired', 'not-valid', 'already-member'].includes(refusal)) {
      store(null);
    }
  }
}

function stored(): string | null {
  try {
    return sessionStorage.getItem(STORAGE_KEY);
  } catch {
    return null;
  }
}

function store(code: string | null): void {
  try {
    if (code) {
      sessionStorage.setItem(STORAGE_KEY, code);
    } else {
      sessionStorage.removeItem(STORAGE_KEY);
    }
  } catch {
    // Storage unavailable: the person opens the link again after signing in.
  }
}
