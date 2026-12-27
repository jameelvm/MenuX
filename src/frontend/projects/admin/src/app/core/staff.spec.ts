import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { TENANT_HEADER, apiInterceptor } from './api';
import { BusinessStore } from './business';
import { StaffApi } from './staff';

describe('StaffApi', () => {
  let api: StaffApi;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([apiInterceptor])),
        provideHttpClientTesting(),
      ],
    });
    api = TestBed.inject(StaffApi);
    http = TestBed.inject(HttpTestingController);
    TestBed.inject(BusinessStore).selectedId.set('b1');
  });

  afterEach(() => {
    http.verify();
    localStorage.clear();
  });

  it('sends an invitation for the selected business', async () => {
    const request = { email: 'a@example.test', roleKey: 'staff', locationIds: ['l1'] };
    const result = api.invite(request);
    const call = http.expectOne({ method: 'POST', url: '/api/invitations' });
    expect(call.request.body).toEqual(request);
    expect(call.request.headers.get(TENANT_HEADER)).toBe('b1');
    call.flush({ id: 'i1' });
    expect(await result).toEqual({ kind: 'done', value: { id: 'i1' } });
  });

  it('reads and accepts own invitations without a business', async () => {
    const list = api.mine();
    const read = http.expectOne('/api/me/invitations');
    expect(read.request.headers.has('X-Tenant-Id')).toBe(false);
    read.flush([]);
    expect(await list).toEqual({ kind: 'done', value: [] });
    const accepted = api.acceptMine('i1');
    const call = http.expectOne({ method: 'POST', url: '/api/me/invitations/i1/accept' });
    expect(call.request.headers.has('X-Tenant-Id')).toBe(false);
    call.flush({ code: 'invitation_not_valid' }, { status: 404, statusText: 'x' });
    expect((await accepted).kind).toBe('not-valid');
  });

  it('changes a role', async () => {
    const result = api.changeRole('m1', 'owner');
    const call = http.expectOne({ method: 'PUT', url: '/api/members/m1/roles' });
    expect(call.request.body).toEqual({ roleKeys: ['owner'] });
    call.flush({ roles: ['owner'] });
    expect((await result).kind).toBe('done');
  });

  it('resends, cancels and removes', async () => {
    const all = Promise.all([api.resend('i1'), api.cancel('i1'), api.removeAccess('m1')]);
    http.expectOne({ method: 'POST', url: '/api/invitations/i1/resend' }).flush({});
    http.expectOne({ method: 'DELETE', url: '/api/invitations/i1' }).flush(null);
    http.expectOne({ method: 'DELETE', url: '/api/members/m1' }).flush(null);
    expect((await all).map((r) => r.kind)).toEqual(['done', 'done', 'done']);
  });

  it.each(['view', 'accept'] as const)(
    '%s keeps the code out of the address and sends no business',
    async (action) => {
      const result = api[action]('the-code');
      const call = http.expectOne({ method: 'POST', url: `/api/invitations/${action}` });
      expect(call.request.body).toEqual({ token: 'the-code' });
      expect(call.request.headers.has(TENANT_HEADER)).toBe(false);
      call.flush({ tenantId: 'b2' });
      expect((await result).kind).toBe('done');
    },
  );

  it.each([
    [403, { code: 'owner_only' }, 'owner-only'],
    [403, { code: 'outside_your_rights' }, 'outside-rights'],
    [403, { code: 'invitation_other_person' }, 'other-person'],
    [403, {}, 'forbidden'],
    [404, { code: 'invitation_not_valid' }, 'not-valid'],
    [404, null, 'not-found'],
    [409, { code: 'already_member' }, 'already-member'],
    [409, { code: 'already_invited' }, 'already-invited'],
    [409, { code: 'last_owner' }, 'last-owner'],
    [409, { code: 'business_unavailable' }, 'business-unavailable'],
    [410, { code: 'invitation_expired' }, 'expired'],
    [429, { code: 'invitation_limit' }, 'limit'],
    [429, { code: 'invitation_too_soon' }, 'too-soon'],
    [400, { errors: { email: ['x'] } }, 'invalid-email'],
    [400, { errors: { locationIds: ['x'] } }, 'failed'],
    [500, null, 'failed'],
    [409, { code: 'toString' }, 'failed'],
  ])('%s %j is %s', async (status, body, kind) => {
    const result = api.members();
    http.expectOne('/api/members').flush(body, { status, statusText: 'x' });
    expect(await result).toEqual({ kind });
  });
});
