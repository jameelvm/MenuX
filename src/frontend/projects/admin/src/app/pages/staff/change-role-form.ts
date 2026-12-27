import {
  Component,
  ElementRef,
  OnInit,
  afterNextRender,
  inject,
  input,
  output,
  signal,
} from '@angular/core';
import { TranslatePipe } from '../../core/i18n';
import { Member, ROLES, RoleKey, StaffApi, StaffRefusal } from '../../core/staff';
import { RoleChoice } from './role-choice';

/** Another role for someone who already joined (D8-8), in the page in place of the list. */
@Component({
  selector: 'adm-change-role-form',
  imports: [TranslatePipe, RoleChoice],
  template: `
    <form
      class="card stack narrow"
      (submit)="$event.preventDefault(); submit()"
      novalidate
      aria-labelledby="staff-title"
    >
      <div>
        <p class="role-name">
          <bdi>{{ member().displayName || member().email }}</bdi>
        </p>
        <p class="muted small">
          <bdi>{{ member().email }}</bdi>
        </p>
      </div>
      <adm-role-choice [(role)]="role" [ownerAllowed]="ownerAllowed()" [disabled]="busy()" />
      @if (role() === 'owner' && member().locationIds.length > 0) {
        <p class="muted">{{ 'staff.ownerGetsAllLocations' | t }}</p>
      }
      @if (isMe()) {
        <p class="notice notice-warning">{{ 'staff.changeOwnRole' | t }}</p>
      }
      @if (refusal(); as r) {
        <p class="notice notice-error" role="alert">{{ 'staff.problem.' + r | t }}</p>
      }
      <div class="row inline-actions invite-actions">
        <button type="button" class="btn" [disabled]="busy()" (click)="closed.emit()">
          {{ 'common.cancel' | t }}
        </button>
        <button type="submit" class="btn btn-primary" [disabled]="busy()">
          {{ (busy() ? 'common.saving' : 'common.save') | t }}
        </button>
      </div>
    </form>
  `,
})
export class ChangeRoleForm implements OnInit {
  readonly member = input.required<Member>();
  readonly ownerAllowed = input.required<boolean>();
  readonly isMe = input.required<boolean>();
  readonly changed = output<RoleKey>();
  readonly closed = output<void>();

  private readonly api = inject(StaffApi);

  protected readonly role = signal<RoleKey | null>(null);
  protected readonly refusal = signal<StaffRefusal | null>(null);
  protected readonly busy = signal(false);

  constructor() {
    const host = inject<ElementRef<HTMLElement>>(ElementRef);
    afterNextRender(() => host.nativeElement.querySelector<HTMLElement>('input:checked')?.focus());
  }

  ngOnInit(): void {
    this.role.set(ROLES.find((r) => this.member().roles.includes(r)) ?? null);
  }

  protected async submit(): Promise<void> {
    const role = this.role();
    if (this.busy() || !role) {
      return;
    }
    if (this.member().roles.length === 1 && this.member().roles[0] === role) {
      this.closed.emit(); // nothing to save
      return;
    }
    this.busy.set(true);
    this.refusal.set(null);
    const result = await this.api.changeRole(this.member().membershipId, role);
    this.busy.set(false);
    if (result.kind === 'done') {
      this.changed.emit(role);
    } else {
      this.refusal.set(result.kind);
    }
  }
}
