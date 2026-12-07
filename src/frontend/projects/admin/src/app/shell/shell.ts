import { Component, computed, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import {
  ActivatedRouteSnapshot,
  NavigationEnd,
  Router,
  RouterLink,
  RouterLinkActive,
  RouterOutlet,
} from '@angular/router';
import { filter, map } from 'rxjs';
import { BusinessStore } from '../core/business';
import { TranslatePipe } from '../core/i18n';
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

  protected readonly accountOpen = signal(false);

  /**
   * Wide pages (lists and editors) opt in with route data `wide: true` and use up to 1600 px;
   * other pages stay at the 1240 px reading width.
   */
  protected readonly wide = toSignal(
    this.router.events.pipe(
      filter((event) => event instanceof NavigationEnd),
      map(() => isWide(this.router.routerState.snapshot.root)),
    ),
    { initialValue: isWide(this.router.routerState.snapshot.root) },
  );

  protected readonly nav = [
    { path: '/home', key: 'nav.home' },
    { path: '/menus', key: 'nav.menus' },
    { path: '/catalog', key: 'nav.catalog' },
    { path: '/modifier-groups', key: 'nav.modifierGroups' },
    { path: '/locations', key: 'nav.locations' },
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

  protected toggleAccount(event: Event): void {
    event.stopPropagation();
    this.accountOpen.update((open) => !open);
  }

  protected switchBusiness(): void {
    this.accountOpen.set(false);
    void this.router.navigate(['/businesses']);
  }
}

function isWide(route: ActivatedRouteSnapshot): boolean {
  let current: ActivatedRouteSnapshot | null = route;
  while (current?.firstChild) {
    current = current.firstChild;
  }
  return current?.data['wide'] === true;
}
