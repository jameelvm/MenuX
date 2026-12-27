import { Component, OnInit, computed, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Access } from '../core/access';
import { BusinessStore } from '../core/business';
import { TranslatePipe } from '../core/i18n';
import { MyInvitations } from '../core/my-invitations';
import { Session } from '../core/session';
import { Icon } from '../shared/icon';
import { WaitingInvitations } from './staff/waiting-invitations';

const DATA_LINKS = [
  {
    path: '/export-data',
    title: 'export.title',
    text: 'home.data.export',
    danger: false,
    needs: 'tenant.export',
  },
  {
    path: '/delete-business',
    title: 'delete.title',
    text: 'home.data.delete',
    danger: true,
    needs: 'tenant.delete',
  },
] as const;

/** Start page for the selected business: its market settings and entry points to the main areas. */
@Component({
  selector: 'adm-home',
  imports: [TranslatePipe, RouterLink, WaitingInvitations, Icon],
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
        <adm-waiting-invitations />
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
                <span class="tile-icon"><adm-icon [name]="tile.icon" /></span>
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

        @if (dataLinks().length > 0) {
          <section class="stack" aria-labelledby="data-title">
            <h2 id="data-title">{{ 'home.data' | t }}</h2>
            <ul class="item-list">
              @for (link of dataLinks(); track link.path) {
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
        }
      </div>
    }
  `,
})
export class Home implements OnInit {
  protected readonly businesses = inject(BusinessStore);
  protected readonly session = inject(Session);

  private readonly access = inject(Access);
  private readonly invitations = inject(MyInvitations);

  ngOnInit(): Promise<void> {
    return this.invitations.load();
  }

  /** Only for someone who may use them: an owner of the whole business. */
  protected readonly dataLinks = computed(() =>
    DATA_LINKS.filter((link) => this.access.canEverywhere(link.needs)),
  );

  protected readonly tiles = [
    {
      path: '/menus',
      title: 'nav.menus',
      text: 'home.tile.menus',
      icon: 'menus',
    },
    {
      path: '/catalog',
      title: 'nav.catalog',
      text: 'home.tile.catalog',
      icon: 'catalog',
    },
    {
      path: '/modifier-groups',
      title: 'nav.modifierGroups',
      text: 'home.tile.modifierGroups',
      icon: 'modifierGroups',
    },
    {
      path: '/locations',
      title: 'nav.locations',
      text: 'home.tile.locations',
      icon: 'locations',
    },
  ] as const;
}
