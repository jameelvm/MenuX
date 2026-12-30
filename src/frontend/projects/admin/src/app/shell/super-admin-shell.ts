import { Component, ElementRef, computed, inject, signal, viewChild } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { TranslatePipe } from '../core/i18n';
import { Session } from '../core/session';
import { Icon, IconName } from '../shared/icon';
import { AppFooter } from './app-footer';
import { LanguageToggle } from './language-toggle';

const STORAGE_KEY = 'menux.admin.superAdminMenu';

/**
 * Frame of the Super Admin pages: the same look as the business screens, with a tinted top bar,
 * a shield badge as the logo, the label
 * "Super Admin" and a menu at the side. One button opens and closes it: on wide screens it shrinks to its icons (and
 * stays that way next time), on phones and tablets it slides over the page.
 */
@Component({
  selector: 'adm-super-admin-shell',
  imports: [
    AppFooter,
    Icon,
    LanguageToggle,
    RouterLink,
    RouterLinkActive,
    RouterOutlet,
    TranslatePipe,
  ],
  host: { class: 'app-frame', '(document:keydown.escape)': 'escape()' },
  template: `
    <a class="skip-link" href="#main">{{ 'a11y.skipToContent' | t }}</a>
    <header class="topbar sa-topbar">
      <div class="topbar-inner">
        <button
          #toggleButton
          type="button"
          class="btn btn-quiet btn-icon sa-toggle"
          (click)="toggle()"
          [attr.aria-expanded]="expanded()"
          aria-controls="sa-menu"
          [attr.aria-label]="(expanded() ? 'a11y.closeNav' : 'a11y.openNav') | t"
        >
          <adm-icon name="menu" />
        </button>
        <a class="brand" routerLink="/platform/businesses">
          <svg class="sa-badge" viewBox="0 0 40 50" aria-hidden="true">
            <path d="M0 0h40v27c0 11-9 18-20 23C9 45 0 38 0 27z" fill="var(--color-accent)" />
            <path
              d="M12 22l6 6 11-12"
              fill="none"
              stroke="var(--color-accent-text)"
              stroke-width="3.5"
              stroke-linecap="round"
              stroke-linejoin="round"
            />
          </svg>
          <span class="sa-brand-name" lang="en" dir="ltr">{{ 'app.name' | t }}</span>
          <span class="chip chip-success">{{ 'user.superAdmin' | t }}</span>
        </a>
        @if (wide()) {
          <div class="topbar-end"><adm-language-toggle /></div>
        }
      </div>
    </header>

    <div class="sa-body" [class.sa-collapsed]="!wide() || collapsed()" [class.sa-open]="open()">
      @if (open()) {
        <div class="sa-backdrop" (click)="open.set(false)"></div>
      }
      <div id="sa-menu" class="sa-menu">
        @if (session.me(); as me) {
          <div class="sa-person">
            <bdi
              ><strong>{{ me.displayName || me.email }}</strong></bdi
            >
            <span class="muted small" dir="ltr">{{ me.email }}</span>
          </div>
        }
        <nav [attr.aria-label]="'a11y.mainNav' | t">
          @for (page of pages; track page.path) {
            <a
              class="menu-item"
              [routerLink]="page.path"
              routerLinkActive="active"
              ariaCurrentWhenActive="page"
              [attr.title]="expanded() ? null : (page.key | t)"
              (click)="open.set(false)"
              ><adm-icon [name]="page.icon" /><span class="sa-label">{{ page.key | t }}</span></a
            >
          }
        </nav>
        <div class="sa-menu-end">
          @if (!wide()) {
            <adm-language-toggle />
          }
          <a
            class="menu-item"
            routerLink="/home"
            [attr.title]="expanded() ? null : ('platform.back' | t)"
            ><adm-icon name="back" /><span class="sa-label">{{ 'platform.back' | t }}</span></a
          >
          <button
            type="button"
            class="menu-item"
            [attr.title]="expanded() ? null : ('user.signOut' | t)"
            (click)="session.signOut()"
          >
            <adm-icon name="signOut" /><span class="sa-label">{{ 'user.signOut' | t }}</span>
          </button>
        </div>
      </div>
      <main id="main" class="page" tabindex="-1"><router-outlet /></main>
    </div>
    <adm-footer />
  `,
})
export class SuperAdminShell {
  protected readonly session = inject(Session);
  private readonly toggleButton = viewChild<ElementRef<HTMLButtonElement>>('toggleButton');

  /** What a Super Admin can do. A new feature is one more line here. */
  protected readonly pages: readonly { path: string; key: string; icon: IconName }[] = [
    { path: '/platform/businesses', key: 'platform.nav.businesses', icon: 'businesses' },
    { path: '/platform/deletions', key: 'deletions.title', icon: 'deletions' },
    { path: '/platform/version-cleanup', key: 'cleanup.title', icon: 'cleanup' },
  ];

  protected readonly wide = signal(true);
  /** Wide screens: only icons. */
  protected readonly collapsed = signal(localStorage.getItem(STORAGE_KEY) === 'collapsed');
  /** Phones and tablets: the menu lies over the page. */
  protected readonly open = signal(false);
  protected readonly expanded = computed(() => (this.wide() ? !this.collapsed() : this.open()));

  constructor() {
    const query = globalThis.matchMedia?.('(min-width: 60.01rem)');
    if (query) {
      this.wide.set(query.matches);
      query.addEventListener('change', (event) => {
        this.wide.set(event.matches);
        this.open.set(false);
      });
    }
  }

  protected toggle(): void {
    if (this.wide()) {
      this.collapsed.update((collapsed) => !collapsed);
      localStorage.setItem(STORAGE_KEY, this.collapsed() ? 'collapsed' : 'expanded');
    } else {
      this.open.update((open) => !open);
    }
  }

  protected escape(): void {
    if (this.open()) {
      this.open.set(false);
      this.toggleButton()?.nativeElement.focus();
    }
  }
}
