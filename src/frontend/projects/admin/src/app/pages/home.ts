import { Component, inject } from '@angular/core';
import { BusinessStore } from '../core/business';
import { TranslatePipe } from '../core/i18n';
import { Session } from '../core/session';

@Component({
  selector: 'adm-home',
  imports: [TranslatePipe],
  template: `
    @if (businesses.current(); as business) {
      <section class="stack">
        <h1>{{ 'home.welcome' | t: { name: session.me()?.displayName ?? '' } }}</h1>
        <p>{{ 'home.business' | t: { business: business.displayName } }}</p>
        <dl class="facts">
          <div>
            <dt>{{ 'home.market' | t }}</dt>
            <dd>{{ 'country.' + business.countryCode | t }}</dd>
          </div>
          <div>
            <dt>{{ 'home.currency' | t }}</dt>
            <dd dir="ltr">{{ business.defaultCurrency }}</dd>
          </div>
          <div>
            <dt>{{ 'home.languages' | t }}</dt>
            <dd dir="ltr">{{ business.supportedLanguages.join(', ') }}</dd>
          </div>
        </dl>
      </section>
    }
  `,
})
export class Home {
  protected readonly businesses = inject(BusinessStore);
  protected readonly session = inject(Session);
}
