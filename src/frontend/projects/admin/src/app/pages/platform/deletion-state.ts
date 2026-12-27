import { Component, input } from '@angular/core';
import { TranslatePipe } from '../../core/i18n';

/** The state of a deletion, or "Needs attention" next to it. */
@Component({
  selector: 'adm-deletion-state',
  imports: [TranslatePipe],
  host: { class: 'row row-tight' },
  template: `
    @if (attention()) {
      <span class="chip chip-error chip-dot">{{ 'deletions.attention' | t }}</span>
    }
    <span
      class="chip chip-dot"
      [class.chip-success]="state() === 'completed' || state() === 'finishing'"
      [class.chip-warning]="state() === 'erasing'"
      >{{ 'deletions.state.' + state() | t }}</span
    >
  `,
})
export class DeletionState {
  readonly state = input.required<string>();
  readonly attention = input(false);
}
