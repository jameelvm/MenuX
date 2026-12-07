import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { firstValueFrom } from 'rxjs';
import { TENANT_HEADER, apiInterceptor } from './api';
import { BusinessStore } from './business';
import { withoutBusiness } from './http-context';
import { Session } from './session';

describe('apiInterceptor', () => {
  let http: HttpClient;
  let backend: HttpTestingController;
  let businesses: BusinessStore;

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([apiInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    http = TestBed.inject(HttpClient);
    backend = TestBed.inject(HttpTestingController);
    businesses = TestBed.inject(BusinessStore);
  });

  afterEach(() => backend.verify());

  it('sends the selected business on API calls only', () => {
    businesses.selectedId.set('b-1');
    void firstValueFrom(http.get('/api/menus'));
    void firstValueFrom(http.get('/api/me/tenants', { context: withoutBusiness() }));
    void firstValueFrom(http.get('/i18n/en.json'));
    expect(backend.expectOne('/api/menus').request.headers.get(TENANT_HEADER)).toBe('b-1');
    expect(backend.expectOne('/api/me/tenants').request.headers.has(TENANT_HEADER)).toBe(false);
    expect(backend.expectOne('/i18n/en.json').request.headers.has(TENANT_HEADER)).toBe(false);
  });

  it('sends no business header when none is selected', () => {
    void firstValueFrom(http.get('/api/me'));
    expect(backend.expectOne('/api/me').request.headers.has(TENANT_HEADER)).toBe(false);
  });

  it('ends the session when the API answers 401', async () => {
    const session = TestBed.inject(Session);
    session.state.set('signed-in');
    const call = firstValueFrom(http.get('/api/menus'));
    backend.expectOne('/api/menus').flush(null, { status: 401, statusText: 'Unauthorized' });
    await expect(call).rejects.toBeTruthy();
    expect(session.state()).toBe('signed-out');
  });
});
