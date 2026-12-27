import { signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../public/i18n/en.json';
import { Access } from '../core/access';
import { BusinessStore } from '../core/business';
import { I18n } from '../core/i18n';
import { Session } from '../core/session';
import { Shell } from './shell';

describe('Shell business state', () => {
  it.each([
    ['active', null],
    ['suspended', 'Your business has been suspended. Please contact MenuX Support for assistance.'],
    ['pending_deletion', 'erased after January 25, 2027'],
    ['deleting', "This can't be undone."],
  ])('%s shows %s', async (status, message) => {
    localStorage.clear();
    const deletion = { requestedAt: '2026-12-26T12:00:00Z', eraseAfter: '2027-01-25T12:00:00Z' };
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: BusinessStore,
          useValue: {
            hasCurrent: signal(true),
            current: signal({ id: 'b1', displayName: 'Nour', status, deletion }),
          },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
    const fixture = TestBed.createComponent(Shell);
    fixture.detectChanges();
    const notice = (fixture.nativeElement as HTMLElement).querySelector('.business-state');
    if (message) {
      expect(notice?.textContent).toContain(message);
    } else {
      expect(notice).toBeNull();
    }
  });
});

describe('Shell for a role', () => {
  let root: HTMLElement;
  let detect: () => void;
  const pages = (nav: string) =>
    Array.from(root.querySelectorAll(`${nav} a`), (a) => a.textContent!.trim());
  const toggle = () => root.querySelector<HTMLButtonElement>('.menu-toggle')!;

  async function show(role: string, permissions: string[], locations: string[]): Promise<void> {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: '**', children: [] }]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: BusinessStore,
          useValue: {
            hasCurrent: signal(true),
            current: signal({ id: 'b1', displayName: 'Nour', status: 'suspended' }),
          },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
    TestBed.inject(Session).me.set({ id: 'u', email: 'ed@example.test', displayName: 'Ed' });
    TestBed.inject(Access).info.set({
      roles: [role],
      permissions,
      locations: locations.map((name) => ({ id: name, name })),
    });
    const fixture = TestBed.createComponent(Shell);
    root = fixture.nativeElement as HTMLElement;
    document.body.append(root);
    detect = () => fixture.detectChanges();
    detect();
  }

  afterEach(() => root.remove());

  it('hides staff and owner links from an editor and shows their role and locations', async () => {
    await show('editor', ['menu.edit'], ['Downtown']);
    expect(pages('.mainnav')).not.toContain('Staff');
    expect(root.querySelector('.business-state a')).toBeNull();
    root.querySelector<HTMLButtonElement>('.avatar')!.click();
    detect();
    const account = root
      .querySelector('#account-menu')!
      .textContent!.replace(/[\u2068\u2069]/g, '');
    expect(account).toContain('Menu editor');
    expect(account).toContain('Only Downtown');
  });

  it('marks a Super Admin in the account menu, and nobody else', async () => {
    await show('owner', [], []);
    root.querySelector<HTMLButtonElement>('.avatar')!.click();
    detect();
    expect(root.querySelector('#account-menu')!.textContent).not.toContain('Super Admin');
    TestBed.inject(Session).me.update((me) => ({ ...me!, superAdmin: true }));
    detect();
    expect(root.querySelector('#account-menu')!.textContent).toContain('Super Admin');
    expect(root.querySelector('#account-menu a[href="/platform/businesses"]')).not.toBeNull();
  });

  it('has the same pages, the role and sign out behind the menu button', async () => {
    await show('owner', ['member.manage', 'tenant.export'], []);
    // D8-9: everyone in the business sees this sentence and nothing else.
    expect(root.querySelector('.business-state')!.textContent!.trim()).toBe(
      'Your business has been suspended. Please contact MenuX Support for assistance.',
    );
    expect(root.querySelector('#mobile-menu')).toBeNull();
    toggle().click();
    detect();
    expect(toggle().getAttribute('aria-expanded')).toBe('true');
    expect(pages('.mobile-nav')).toEqual(pages('.mainnav'));
    expect(pages('.mobile-nav')).toContain('Staff');
    expect(root.querySelectorAll('.mobile-nav a svg')).toHaveLength(6);
    const menu = root.querySelector('#mobile-menu')!;
    expect(menu.textContent).toContain('Owner');
    expect(menu.textContent).not.toContain('Only');
    expect(menu.textContent).toContain('Sign out');

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    detect();
    expect(root.querySelector('#mobile-menu')).toBeNull();
    expect(document.activeElement).toBe(toggle());

    toggle().click();
    detect();
    root.querySelector<HTMLElement>('.mobile-nav a')!.click();
    detect();
    expect(root.querySelector('#mobile-menu')).toBeNull();
  });
});
