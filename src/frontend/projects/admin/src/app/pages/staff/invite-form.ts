import {
  Component,
  ElementRef,
  OnInit,
  afterNextRender,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { TranslatePipe } from '../../core/i18n';
import { Location } from '../../core/locations';
import { Invitation, RoleKey, StaffApi, StaffRefusal } from '../../core/staff';
import { RoleChoice } from './role-choice';

/** Email, role and locations for a new invitation (D8-8), in the page in place of the list. An owner always has every location. */
@Component({
  selector: 'adm-invite-form',
  imports: [TranslatePipe, RoleChoice],
  template: `
    <form
      class="card stack narrow"
      (submit)="$event.preventDefault(); submit()"
      novalidate
      aria-labelledby="staff-title"
    >
      <div class="field">
        <label for="invite-email">{{ 'staff.email' | t }}</label>
        <input
          #emailInput
          id="invite-email"
          type="email"
          dir="ltr"
          autocomplete="off"
          maxlength="254"
          [value]="email()"
          (input)="setEmail($event)"
          [disabled]="busy()"
          [attr.aria-invalid]="emailWrong() ? 'true' : null"
          aria-describedby="invite-email-hint invite-email-error"
        />
        <span id="invite-email-hint" class="field-hint">{{ 'staff.emailHint' | t }}</span>
        <p id="invite-email-error" class="field-error" role="alert">
          @if (emailWrong()) {
            {{ 'staff.emailWrong' | t }}
          }
        </p>
      </div>

      <adm-role-choice [(role)]="role" [ownerAllowed]="ownerAllowed()" [disabled]="busy()" />

      @if (role() === 'owner') {
        <p class="muted">{{ 'staff.ownerAllLocations' | t }}</p>
      } @else if (locations().length > 0) {
        <fieldset class="plain-fieldset stack-tight" [disabled]="busy()">
          <legend class="field-label">{{ 'staff.locations' | t }}</legend>
          @if (allLocationsAllowed()) {
            <label class="check">
              <input
                type="checkbox"
                [checked]="everywhere()"
                (change)="everywhere.set(!everywhere())"
              />
              {{ 'staff.allLocations' | t }}
            </label>
          }
          @if (!everywhere()) {
            <ul class="check-list invite-locations">
              @for (location of locations(); track location.id) {
                <li>
                  <label class="check">
                    <input
                      type="checkbox"
                      [checked]="chosen().has(location.id)"
                      (change)="toggle(location.id)"
                    />
                    <bdi>{{ location.name }}</bdi>
                  </label>
                </li>
              }
            </ul>
            <p class="field-error" role="alert">
              @if (noLocation()) {
                {{ 'staff.chooseLocation' | t }}
              }
            </p>
          }
        </fieldset>
      }

      @if (refusal(); as r) {
        <p class="notice notice-error" role="alert">{{ 'staff.problem.' + r | t }}</p>
      }
      <div class="row inline-actions invite-actions">
        <button type="button" class="btn" [disabled]="busy()" (click)="cancelled.emit()">
          {{ 'common.cancel' | t }}
        </button>
        <button type="submit" class="btn btn-primary" [disabled]="busy()">
          {{ (busy() ? 'staff.inviting' : 'staff.sendInvitation') | t }}
        </button>
      </div>
    </form>
  `,
})
export class InviteForm implements OnInit {
  /** The locations the signed-in person has. */
  readonly locations = input.required<readonly Location[]>();
  /** False for someone who has only some locations: they choose among their own. */
  readonly allLocationsAllowed = input.required<boolean>();
  readonly ownerAllowed = input.required<boolean>();
  readonly invited = output<Invitation>();
  readonly cancelled = output<void>();

  private readonly api = inject(StaffApi);
  private readonly emailInput = viewChild.required<ElementRef<HTMLInputElement>>('emailInput');

  protected readonly email = signal('');
  protected readonly role = signal<RoleKey | null>('editor');
  protected readonly everywhere = signal(true);
  protected readonly chosen = signal<ReadonlySet<string>>(new Set());
  protected readonly emailWrong = signal(false);
  protected readonly noLocation = signal(false);
  protected readonly refusal = signal<StaffRefusal | null>(null);
  protected readonly busy = signal(false);

  constructor() {
    afterNextRender(() => this.emailInput().nativeElement.focus());
  }

  ngOnInit(): void {
    this.everywhere.set(this.allLocationsAllowed());
  }

  protected setEmail(event: Event): void {
    this.email.set((event.target as HTMLInputElement).value);
    this.emailWrong.set(false);
    this.refusal.set(null);
  }

  protected toggle(id: string): void {
    this.noLocation.set(false);
    this.chosen.update((old) => {
      const next = new Set(old);
      if (!next.delete(id)) {
        next.add(id);
      }
      return next;
    });
  }

  protected async submit(): Promise<void> {
    const role = this.role();
    if (this.busy() || !role) {
      return;
    }
    const email = this.email().trim();
    const limited = role !== 'owner' && !this.everywhere();
    // An empty list would mean every location, so "none chosen" must never be sent.
    this.noLocation.set(limited && this.chosen().size === 0);
    this.emailWrong.set(!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email));
    this.refusal.set(null);
    if (this.emailWrong() || this.noLocation()) {
      return;
    }
    this.busy.set(true);
    const result = await this.api.invite({
      email,
      roleKey: role,
      locationIds: limited ? [...this.chosen()] : [],
    });
    this.busy.set(false);
    if (result.kind === 'done') {
      this.invited.emit(result.value);
    } else if (result.kind === 'invalid-email') {
      this.emailWrong.set(true);
    } else {
      this.refusal.set(result.kind);
    }
  }
}
