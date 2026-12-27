import { NgTemplateOutlet } from '@angular/common';
import { Component, ElementRef, computed, inject, signal, viewChild } from '@angular/core';
import { Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { Access, Permission } from '../core/access';
import { BusinessStore } from '../core/business';
import { I18n, TranslatePipe } from '../core/i18n';
import { Session } from '../core/session';
import { isRole } from '../core/staff';
import { isolate } from '../pages/menus/publish-text';
import { Icon, IconName } from '../shared/icon';
import { AppFooter } from './app-footer';
import { LanguageToggle } from './language-toggle';

/**
 * Application shell (Menu Studio design): top bar with the brand, the current business, the main navigation
 * once a business is selected, the language switch and the account menu; page content below. On phones and tablets
 * the navigation, language and account are behind one menu button, so the bar stays one slim row.
 */
@Component({
  selector: 'adm-shell',
  imports: [
    NgTemplateOutlet,
    RouterOutlet,
    RouterLink,
    RouterLinkActive,
    TranslatePipe,
    LanguageToggle,
    AppFooter,
    Icon,
  ],
  templateUrl: './shell.html',
  host: {
    class: 'app-frame',
    '(document:click)': 'close()',
    '(document:keydown.escape)': 'escape()',
  },
})
export class Shell {
  protected readonly session = inject(Session);
  protected readonly businesses = inject(BusinessStore);
  private readonly router = inject(Router);
  private readonly i18n = inject(I18n);

  protected readonly access = inject(Access);
  private readonly menuButton = viewChild<ElementRef<HTMLButtonElement>>('menuButton');

  protected readonly accountOpen = signal(false);
  /** The menu of the slim bar. */
  protected readonly menuOpen = signal(false);

  private readonly allPages: readonly {
    path: string;
    key: string;
    icon: IconName;
    needs?: Permission;
  }[] = [
    { path: '/home', key: 'nav.home', icon: 'home' },
    { path: '/menus', key: 'nav.menus', icon: 'menus' },
    { path: '/catalog', key: 'nav.catalog', icon: 'catalog' },
    { path: '/modifier-groups', key: 'nav.modifierGroups', icon: 'modifierGroups' },
    { path: '/locations', key: 'nav.locations', icon: 'locations' },
    { path: '/staff', key: 'nav.staff', icon: 'staff', needs: 'member.manage' },
  ];
  protected readonly nav = computed(() =>
    this.allPages.filter((page) => !page.needs || this.access.can(page.needs)),
  );

  /** The person's own role in the selected business, and the locations if limited to some. */
  protected readonly role = computed(() =>
    (this.access.info()?.roles ?? [])
      .map((key) => (isRole(key) ? this.i18n.t(`role.${key}`) : key))
      .join(' · '),
  );
  protected readonly places = computed(() =>
    new Intl.ListFormat(this.i18n.lang(), { type: 'conjunction' }).format(
      (this.access.info()?.locations ?? []).map((l) => isolate(l.name)),
    ),
  );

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

  protected toggleMenu(event: Event): void {
    event.stopPropagation();
    this.menuOpen.update((open) => !open);
  }

  protected close(): void {
    this.accountOpen.set(false);
    this.menuOpen.set(false);
  }

  protected escape(): void {
    if (this.menuOpen()) {
      this.menuButton()?.nativeElement.focus();
    }
    this.close();
  }

  protected switchBusiness(): void {
    this.close();
    void this.router.navigate(['/businesses']);
  }
}
