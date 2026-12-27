import { Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { BusinessStore } from '../core/business';
import { TranslatePipe } from '../core/i18n';
import { Session } from '../core/session';

/** Start page for the selected business: its market settings and entry points to the main areas. */
@Component({
  selector: 'adm-home',
  imports: [TranslatePipe, RouterLink],
  template: `
    @if (businesses.current(); as business) {
      <div class="page-header">
        <div class="page-header-text">
          <h1>{{ 'home.welcome' | t: { name: session.me()?.displayName ?? '' } }}</h1>
          <p class="page-lead">{{ 'home.business' | t: { business: business.displayName } }}</p>
        </div>
        <span class="chip chip-dot" [class.chip-success]="business.status === 'active'">{{
          'business.status.' + business.status | t
        }}</span>
      </div>

      <div class="stack">
        <section class="card" aria-labelledby="details-title">
          <div class="card-header">
            <h2 id="details-title">{{ 'home.details' | t }}</h2>
          </div>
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
              <dd dir="ltr">{{ business.supportedLanguages.join(' · ') }}</dd>
            </div>
          </dl>
        </section>

        <section class="stack" aria-labelledby="start-title">
          <h2 id="start-title">{{ 'home.start' | t }}</h2>
          <div class="grid-tiles">
            @for (tile of tiles; track tile.path) {
              <a class="tile" [routerLink]="tile.path">
                <span class="tile-icon" aria-hidden="true">
                  <svg
                    class="icon"
                    viewBox="0 0 24 24"
                    fill="none"
                    stroke="currentColor"
                    stroke-width="1.8"
                    stroke-linecap="round"
                    stroke-linejoin="round"
                  >
                    @for (d of tile.icon; track $index) {
                      <path [attr.d]="d" />
                    }
                  </svg>
                </span>
                <h3>{{ tile.title | t }}</h3>
                <p class="muted">{{ tile.text | t }}</p>
                <span class="tile-cta">
                  {{ 'home.open' | t }}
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
                    <path d="M5 12h14" />
                    <path d="M13 6l6 6-6 6" />
                  </svg>
                </span>
              </a>
            }
          </div>
        </section>

        <section class="stack" aria-labelledby="data-title">
          <h2 id="data-title">{{ 'home.data' | t }}</h2>
          <ul class="item-list">
            @for (link of dataLinks; track link.path) {
              <li>
                <a class="item-row" [routerLink]="link.path">
                  <span class="item-text">
                    <span class="item-name" [class.danger-text]="link.danger">{{
                      link.title | t
                    }}</span>
                    <span class="item-meta">{{ link.text | t }}</span>
                  </span>
                  <svg
                    class="icon icon-directional item-chevron"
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
                </a>
              </li>
            }
          </ul>
        </section>
      </div>
    }
  `,
})
export class Home {
  protected readonly businesses = inject(BusinessStore);
  protected readonly session = inject(Session);

  protected readonly dataLinks = [
    { path: '/export-data', title: 'export.title', text: 'home.data.export', danger: false },
    { path: '/delete-business', title: 'delete.title', text: 'home.data.delete', danger: true },
  ] as const;

  protected readonly tiles = [
    {
      path: '/menus',
      title: 'nav.menus',
      text: 'home.tile.menus',
      icon: ['M4 5h16', 'M4 12h16', 'M4 19h10'],
    },
    {
      path: '/catalog',
      title: 'nav.catalog',
      text: 'home.tile.catalog',
      icon: ['M4 4h7v7H4z', 'M13 4h7v7h-7z', 'M4 13h7v7H4z', 'M13 13h7v7h-7z'],
    },
    {
      path: '/modifier-groups',
      title: 'nav.modifierGroups',
      text: 'home.tile.modifierGroups',
      icon: ['M4 7h10', 'M18 7h2', 'M4 17h2', 'M10 17h10', 'M16 5v4', 'M8 15v4'],
    },
    {
      path: '/locations',
      title: 'nav.locations',
      text: 'home.tile.locations',
      icon: [
        'M12 21s-7-6.1-7-11a7 7 0 0 1 14 0c0 4.9-7 11-7 11z',
        'M12 12.5a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5z',
      ],
    },
  ] as const;
}
