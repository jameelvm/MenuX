import { Component, inject } from '@angular/core';
import { Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { BusinessStore } from '../core/business';
import { TranslatePipe } from '../core/i18n';
import { Session } from '../core/session';
import { LanguageToggle } from './language-toggle';

/** Application shell: header (business, language, user), side navigation once a business is selected, content. */
@Component({
  selector: 'adm-shell',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, TranslatePipe, LanguageToggle],
  templateUrl: './shell.html',
})
export class Shell {
  protected readonly session = inject(Session);
  protected readonly businesses = inject(BusinessStore);
  private readonly router = inject(Router);

  protected readonly nav = [
    { path: '/home', key: 'nav.home' },
    { path: '/menus', key: 'nav.menus' },
    { path: '/catalog', key: 'nav.catalog' },
    { path: '/modifier-groups', key: 'nav.modifierGroups' },
    { path: '/locations', key: 'nav.locations' },
  ] as const;

  protected switchBusiness(): void {
    void this.router.navigate(['/businesses']);
  }
}
