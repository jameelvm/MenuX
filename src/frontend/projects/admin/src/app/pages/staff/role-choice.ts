import { Component, computed, input, model } from '@angular/core';
import { TranslatePipe } from '../../core/i18n';
import { ROLES, RoleKey } from '../../core/staff';

/** One role, with what it may do. Owner is offered to owners only; the API checks it again. */
@Component({
  selector: 'adm-role-choice',
  imports: [TranslatePipe],
  template: `
    <fieldset class="plain-fieldset role-choices" [disabled]="disabled()">
      <legend class="field-label">{{ 'staff.role' | t }}</legend>
      @for (option of roles(); track option) {
        <label class="role-choice" [class.role-choice-on]="role() === option">
          <input
            type="radio"
            name="staff-role"
            [value]="option"
            [checked]="role() === option"
            (change)="role.set(option)"
          />
          <span>
            <span class="role-name">{{ 'role.' + option | t }}</span>
            <span class="muted small">{{ 'role.' + option + '.can' | t }}</span>
          </span>
        </label>
      }
    </fieldset>
  `,
})
export class RoleChoice {
  readonly role = model.required<RoleKey | null>();
  readonly ownerAllowed = input.required<boolean>();
  readonly disabled = input(false);

  protected readonly roles = computed(() =>
    ROLES.filter((r) => r !== 'owner' || this.ownerAllowed()),
  );
}
