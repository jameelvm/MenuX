import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MembersApi } from './members';
import { Session } from './session';

describe('MembersApi', () => {
  let api: MembersApi;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(MembersApi);
    http = TestBed.inject(HttpTestingController);
    TestBed.inject(Session).me.set({ id: 'u1', email: 'o@example.test', displayName: 'Olivia' });
  });

  afterEach(() => http.verify());

  it('knows the signed-in person without a request', async () => {
    expect(await api.nameOf('u1')).toBe('Olivia');
  });

  it('finds a colleague, and not someone who left', async () => {
    const list = [{ userId: 'u2', displayName: 'Adam' }];
    const adam = api.nameOf('u2');
    http.expectOne('/api/members').flush(list);
    expect(await adam).toBe('Adam');
    const gone = api.nameOf('u3');
    http.expectOne('/api/members').flush(list);
    expect(await gone).toBeNull();
  });

  it('has no name when the member list is not allowed', async () => {
    const name = api.nameOf('u2');
    http.expectOne('/api/members').flush(null, { status: 403, statusText: 'Forbidden' });
    expect(await name).toBeNull();
  });

  it('finds several people with one request', async () => {
    const names = api.namesOf(['u1', 'u2', 'u3']);
    http.expectOne('/api/members').flush([{ userId: 'u2', displayName: 'Adam' }]);
    expect([...(await names)]).toEqual([
      ['u1', 'Olivia'],
      ['u2', 'Adam'],
    ]);
  });
});
