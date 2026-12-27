import { Component, input } from '@angular/core';
import { TranslatePipe } from '../../core/i18n';
import { PlatformBusiness } from '../../core/platform';

/** Both facts at once: a business can be suspended and waiting for deletion (D8-4). */
@Component({
  selector: 'adm-business-status',
  imports: [TranslatePipe],
  host: { class: 'row row-tight' },
  template: `
    @if (business().suspendedAt) {
      <span class="chip chip-warning chip-dot">{{ 'business.status.suspended' | t }}</span>
    }
    @if (business().status !== 'suspended') {
      <span
        class="chip chip-dot"
        [class.chip-success]="business().status === 'active'"
        [class.chip-warning]="business().status === 'pending_deletion'"
        >{{ 'business.status.' + business().status | t }}</span
      >
    }
  `,
})
export class BusinessStatus {
  readonly business = input.required<PlatformBusiness>();
}
