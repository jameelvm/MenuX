import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { QrCodesApi, QrRefusal } from './qr-codes';

describe('QrCodesApi', () => {
  let api: QrCodesApi;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(QrCodesApi);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('lists the codes of a location', async () => {
    const codes = api.list('l1');
    http.expectOne('/api/locations/l1/qr-codes').flush({ codes: [{ code: 'c1' }] });
    expect(await codes).toEqual([{ code: 'c1' }]);
  });

  it('creates a named code with an idempotency key', async () => {
    const done = api.create('l1', 'Front window', 'key-12345');
    const req = http.expectOne('/api/locations/l1/qr-codes');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ name: 'Front window' });
    expect(req.request.headers.get('Idempotency-Key')).toBe('key-12345');
    req.flush({ code: 'c1' }, { status: 201, statusText: 'Created' });
    expect(await done).toEqual({ kind: 'done', value: { code: 'c1' } });
  });

  it('revokes a code', async () => {
    const done = api.revoke('c1');
    const req = http.expectOne('/api/qr-codes/c1/revoke');
    expect(req.request.method).toBe('POST');
    req.flush({ code: 'c1', status: 'REVOKED' });
    expect(await done).toMatchObject({ kind: 'done', value: { status: 'REVOKED' } });
  });

  it('fetches an image as a file', async () => {
    const done = api.image('c1', 'png', 2048);
    const req = http.expectOne('/api/qr-codes/c1/image?format=png&size=2048');
    expect(req.request.responseType).toBe('blob');
    const blob = new Blob(['x'], { type: 'image/png' });
    req.flush(blob);
    expect(await done).toEqual({ kind: 'done', value: blob });
  });

  it('reports a revoked code when its image is refused', async () => {
    const done = api.image('c1', 'svg', 1024);
    http
      .expectOne((r) => r.url === '/api/qr-codes/c1/image')
      .flush(new Blob(['{"code":"qr_revoked"}']), { status: 409, statusText: 'Conflict' });
    expect(await done).toEqual({ kind: 'revoked' });
  });

  const refusals: readonly [number, object | null, Record<string, string>, QrRefusal][] = [
    [400, { errors: { name: ['1–40'] } }, {}, { kind: 'invalid' }],
    [403, null, {}, { kind: 'forbidden' }],
    [403, { code: 'tenant_not_active' }, {}, { kind: 'not-active' }],
    [404, null, {}, { kind: 'not-found' }],
    [422, { code: 'idempotency_key_reused' }, {}, { kind: 'key-reused' }],
    [429, null, { 'Retry-After': '1800' }, { kind: 'rate-limited', seconds: 1800 }],
    [429, null, {}, { kind: 'rate-limited', seconds: 60 }],
    [500, null, {}, { kind: 'unknown' }],
    [503, null, {}, { kind: 'unknown' }],
  ];
  for (const [status, body, headers, expected] of refusals) {
    it(`maps ${status} ${JSON.stringify({ ...body, ...headers })} to ${expected.kind}`, async () => {
      const done = api.create('l1', 'A', 'key-12345');
      http
        .expectOne('/api/locations/l1/qr-codes')
        .flush(body, { status, statusText: 'Refused', headers });
      expect(await done).toEqual(expected);
    });
  }

  it('reports a lost answer as unknown, because the code may have been created', async () => {
    const done = api.create('l1', 'A', 'key-12345');
    http.expectOne('/api/locations/l1/qr-codes').error(new ProgressEvent('error'));
    expect(await done).toEqual({ kind: 'unknown' });
  });
});
