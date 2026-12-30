import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../public/i18n/en.json';
import { I18n } from '../core/i18n';
import { SuperAdminShell } from './super-admin-shell';

describe('SuperAdminShell', () => {
  const original = globalThis.matchMedia;
  let fixture: ComponentFixture<SuperAdminShell>;
  const root = () => fixture.nativeElement as HTMLElement;
  const toggle = () => root().querySelector<HTMLButtonElement>('.sa-toggle')!;
  const expanded = () => toggle().getAttribute('aria-expanded');

  async function show(wide: boolean): Promise<void> {
    globalThis.matchMedia = (() => ({
      matches: wide,
      addEventListener: () => undefined,
    })) as unknown as typeof matchMedia;
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: '**', children: [] }]),
        provideHttpClient(),
        provideHttpClientTesting(),
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
    create();
  }

  function create(): void {
    fixture = TestBed.createComponent(SuperAdminShell);
    document.body.append(root());
    fixture.detectChanges();
  }

  beforeEach(() => localStorage.clear());
  afterEach(() => {
    root().remove();
    globalThis.matchMedia = original;
  });

  it('says Super Admin and links to the businesses and back', async () => {
    await show(true);
    expect(root().querySelector('.brand')!.textContent).toContain('Super Admin');
    expect(
      Array.from(root().querySelectorAll('.sa-menu a'), (a) => a.getAttribute('href')),
    ).toEqual([
      '/platform/businesses',
      '/platform/deletions',
      '/platform/version-cleanup',
      '/home',
    ]);
  });

  it('shrinks to icons on a wide screen, keeps the names, and remembers it', async () => {
    await show(true);
    expect(expanded()).toBe('true');
    toggle().click();
    fixture.detectChanges();
    expect(expanded()).toBe('false');
    expect(root().querySelector('.sa-collapsed .sa-menu a')!.getAttribute('title')).toBe(
      'Businesses',
    );
    root().remove();
    create();
    expect(expanded()).toBe('false');
  });

  it('opens over the page on a phone; Escape and choosing a page close it', async () => {
    await show(false);
    expect(expanded()).toBe('false');
    toggle().click();
    fixture.detectChanges();
    expect(root().querySelector('.sa-open')).not.toBeNull();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    fixture.detectChanges();
    expect(expanded()).toBe('false');
    expect(document.activeElement).toBe(toggle());
    toggle().click();
    fixture.detectChanges();
    root().querySelector<HTMLElement>('.sa-menu nav a')!.click();
    fixture.detectChanges();
    expect(expanded()).toBe('false');
  });
});
