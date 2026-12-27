import { Component, computed, inject, signal } from '@angular/core';
import { Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { BusinessStore } from '../core/business';
import { I18n, TranslatePipe } from '../core/i18n';
import { Session } from '../core/session';
import { AppFooter } from './app-footer';
import { LanguageToggle } from './language-toggle';

/**
 * Application shell (Menu Studio design): top bar with the brand, the current business, the main navigation
 * once a business is selected, the language switch and the account menu; page content below.
 */
@Component({
  selector: 'adm-shell',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, TranslatePipe, LanguageToggle, AppFooter],
  templateUrl: './shell.html',
  host: {
    class: 'app-frame',
    '(document:click)': 'accountOpen.set(false)',
    '(document:keydown.escape)': 'accountOpen.set(false)',
  },
})
export class Shell {
  protected readonly session = inject(Session);
  protected readonly businesses = inject(BusinessStore);
  private readonly router = inject(Router);
  private readonly i18n = inject(I18n);

  protected readonly accountOpen = signal(false);

  protected readonly nav = [
    { path: '/home', key: 'nav.home' },
    { path: '/menus', key: 'nav.menus' },
    { path: '/catalog', key: 'nav.catalog' },
    { path: '/modifier-groups', key: 'nav.modifierGroups' },
    { path: '/locations', key: 'nav.locations' },
    { path: '/staff', key: 'nav.staff' },
  ] as const;

  /** Up to two initials from the display name (any script), else the first letter of the email. */
  protected readonly initials = computed(() => {
    const me = this.session.me();
    const name = me?.displayName?.trim();
    if (name) {
      return name
        .split(/\s+/)
        .slice(0, 2)
        .map((part) => Array.from(part)[0] ?? '')
        .join('')
        .toUpperCase();
    }
    return (Array.from(me?.email ?? '?')[0] ?? '?').toUpperCase();
  });

  /** The day from which a business with a deletion request is erased. */
  protected readonly eraseDate = computed(() => {
    const at = this.businesses.current()?.deletion?.eraseAfter;
    return at
      ? new Intl.DateTimeFormat(this.i18n.lang(), { dateStyle: 'long' }).format(new Date(at))
      : '';
  });

  protected toggleAccount(event: Event): void {
    event.stopPropagation();
    this.accountOpen.update((open) => !open);
  }

  protected switchBusiness(): void {
    this.accountOpen.set(false);
    void this.router.navigate(['/businesses']);
  }
}
