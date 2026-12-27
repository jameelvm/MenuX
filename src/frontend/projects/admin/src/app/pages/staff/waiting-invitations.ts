import { Component, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { BusinessStore } from '../../core/business';
import { I18n, TranslatePipe } from '../../core/i18n';
import { MyInvitations } from '../../core/my-invitations';
import { MyInvitation, StaffRefusal, isRole } from '../../core/staff';
import { isolate } from '../menus/publish-text';

/** Refusals with their own text on the invitation page; anything else is a general problem. */
const EXPLAINED: readonly StaffRefusal[] = [
  'expired',
  'not-valid',
  'already-member',
  'business-unavailable',
];

/** Invitations the signed-in person can accept here, without the link in the email. Only the button joins. */
@Component({
  selector: 'adm-waiting-invitations',
  imports: [TranslatePipe],
  host: { '[hidden]': '!problem() && mine.list().length === 0' },
  template: `
    <section class="stack-tight" aria-labelledby="my-invitations-title">
      <h2 id="my-invitations-title" class="visually-hidden">{{ 'invitations.title' | t }}</h2>
      @if (problem(); as p) {
        <p class="notice notice-error" role="alert">{{ 'accept.problem.' + p | t }}</p>
      }
      @for (invitation of mine.list(); track invitation.id) {
        <div class="card invitation-card">
          <div class="item-text">
            <h3>{{ 'accept.title' | t: { business: isolate(invitation.businessName) } }}</h3>
            @if (invitation.invitedBy; as name) {
              <p>{{ 'accept.by' | t: { name: isolate(name) } }}</p>
            }
            <p class="muted small location-meta">
              <span>{{ roleName(invitation.roleKey) }}</span>
              <span>{{ places(invitation) }}</span>
            </p>
          </div>
          <button
            type="button"
            class="btn btn-primary"
            [disabled]="busy()"
            (click)="accept(invitation)"
          >
            {{ (busy() ? 'accept.joining' : 'accept.button') | t
            }}<span class="visually-hidden"> {{ invitation.businessName }}</span>
          </button>
        </div>
      }
    </section>
  `,
})
export class WaitingInvitations {
  protected readonly mine = inject(MyInvitations);
  private readonly businesses = inject(BusinessStore);
  private readonly router = inject(Router);
  private readonly i18n = inject(I18n);

  protected readonly isolate = isolate;
  protected readonly busy = signal(false);
  protected readonly problem = signal<StaffRefusal | null>(null);

  protected roleName(key: string): string {
    return isRole(key) ? this.i18n.t(`role.${key}`) : key;
  }

  protected places(invitation: MyInvitation): string {
    return invitation.locations.length === 0
      ? this.i18n.t('staff.allLocations')
      : new Intl.ListFormat(this.i18n.lang(), { type: 'conjunction' }).format(
          invitation.locations.map(isolate),
        );
  }

  protected async accept(invitation: MyInvitation): Promise<void> {
    if (this.busy()) {
      return;
    }
    this.busy.set(true);
    this.problem.set(null);
    const result = await this.mine.accept(invitation.id);
    if (result.kind === 'done') {
      this.businesses.businesses.set(null); // the list was read before joining
      try {
        await this.businesses.select(result.value.tenantId);
      } catch {
        // The home page loads the business again or offers the list.
      }
      await this.router.navigateByUrl('/home');
    } else {
      this.problem.set(EXPLAINED.includes(result.kind) ? result.kind : 'failed');
    }
    await this.mine.load(); // without this one, or without what changed meanwhile
    this.busy.set(false);
  }
}
