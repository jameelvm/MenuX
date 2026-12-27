import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { TENANT_HEADER, apiInterceptor } from './api';
import { Access } from './access';
import { BusinessStore } from './business';

const profile = (id: string) => ({
  id,
  slug: id,
  displayName: id,
  businessType: 'restaurant',
  countryCode: 'US',
  defaultCurrency: 'USD',
  defaultLanguage: 'en-US',
  supportedLanguages: ['en-US'],
  marketPack: 'us',
  status: 'active',
});
const summary = (id: string) => ({ id, slug: id, displayName: id, status: 'active' });

/** Lets pending promise continuations run, so the store issues its next request. */
const settle = () => new Promise<void>((resolve) => setTimeout(resolve));

describe('BusinessStore', () => {
  let store: BusinessStore;
  let backend: HttpTestingController;

  function setUp(): void {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([apiInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    store = TestBed.inject(BusinessStore);
    backend = TestBed.inject(HttpTestingController);
  }

  beforeEach(() => localStorage.clear());
  afterEach(() => backend.verify());

  async function flushSoon(url: string, body: object, status = 200): Promise<void> {
    await settle();
    const request = backend.expectOne(url);
    request.flush(body, { status, statusText: status === 200 ? 'OK' : 'Error' });
  }

  const editor = { roles: ['editor'], permissions: ['menu.edit'], locations: [] };

  it('selects the only business automatically', async () => {
    setUp();
    const result = store.ensureSelected();
    await flushSoon('/api/me/tenants', [summary('b-1')]);
    await flushSoon('/api/tenant', profile('b-1'));
    await flushSoon('/api/tenant/access', editor);
    expect(await result).toBe(true);
    expect(TestBed.inject(Access).can('menu.publish')).toBe(false);
    expect(store.current()?.id).toBe('b-1');
    expect(localStorage.getItem('menux.admin.business')).toBe('b-1');
  });

  it('returns to the remembered business and sends it as the tenant header', async () => {
    localStorage.setItem('menux.admin.business', 'b-2');
    setUp();
    const result = store.ensureSelected();
    await flushSoon('/api/me/tenants', [summary('b-1'), summary('b-2')]);
    await settle();
    const request = backend.expectOne('/api/tenant');
    expect(request.request.headers.get(TENANT_HEADER)).toBe('b-2');
    request.flush(profile('b-2'));
    await flushSoon('/api/tenant/access', {}, 500); // the business opens without it
    expect(await result).toBe(true);
    expect(TestBed.inject(Access).info()).toBeNull();
  });

  it('asks the user to choose when there are several businesses and none remembered', async () => {
    setUp();
    const result = store.ensureSelected();
    await flushSoon('/api/me/tenants', [summary('b-1'), summary('b-2')]);
    expect(await result).toBe(false);
  });

  it('forgets a remembered business the user lost access to', async () => {
    localStorage.setItem('menux.admin.business', 'gone');
    setUp();
    const result = store.ensureSelected();
    await flushSoon('/api/me/tenants', [summary('b-1'), summary('b-2')]);
    expect(await result).toBe(false);
    expect(store.lostAccess()).toBe(true);
    expect(store.selectedId()).toBeNull();
  });

  it('clears the selection when the API answers 404 for the business', async () => {
    setUp();
    const result = store.select('b-9');
    await flushSoon('/api/tenant/access', { title: 'Not found' }, 404);
    await flushSoon('/api/tenant', { title: 'Not found' }, 404);
    expect(await result).toBe(false);
    expect(store.selectedId()).toBeNull();
    expect(store.lostAccess()).toBe(true);
  });
});
