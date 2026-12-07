import { Component, input } from '@angular/core';
import { TranslatePipe } from '../core/i18n';

/** Navigation target for screens built in the next week-4 slices. */
@Component({
  selector: 'adm-placeholder',
  imports: [TranslatePipe],
  template: `
    <section class="stack">
      <h1>{{ titleKey() | t }}</h1>
      <p>{{ 'placeholder.lead' | t }}</p>
    </section>
  `,
})
export class Placeholder {
  /** From the route's data (component input binding). */
  readonly titleKey = input('nav.home');
}
