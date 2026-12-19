import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { PublishRequestResult, PublishingApi } from './publishing';

describe('PublishingApi', () => {
  let api: PublishingApi;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(PublishingApi);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('reads the publication and a job of a menu', async () => {
    const publication = api.publication('m1');
    http.expectOne('/api/menus/m1/publication').flush({ status: 'LIVE' });
    expect((await publication).status).toBe('LIVE');

    const job = api.job('m1', 'j1');
    http.expectOne('/api/menus/m1/publish-jobs/j1').flush({ status: 'BUILDING' });
    expect((await job).status).toBe('BUILDING');
  });

  it('publishes the draft version on screen with an idempotency key', async () => {
    const done = api.publish('m1', 7, 'key-12345');
    const req = http.expectOne('/api/menus/m1/publish');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ expectedDraftVersion: 7 });
    expect(req.request.headers.get('Idempotency-Key')).toBe('key-12345');
    req.flush({ jobId: 'j1', status: 'REQUESTED' }, { status: 202, statusText: 'Accepted' });
    expect(await done).toMatchObject({ kind: 'started', job: { jobId: 'j1' } });
  });

  const refusals: readonly [number, object | null, PublishRequestResult][] = [
    [400, { errors: { menu: ['archived'] } }, { kind: 'rejected' }],
    [403, null, { kind: 'forbidden' }],
    [403, { code: 'tenant_not_active' }, { kind: 'not-active' }],
    [404, null, { kind: 'not-found' }],
    [409, { code: 'version_conflict', currentVersion: 8 }, { kind: 'conflict' }],
    [
      409,
      { code: 'publishing_in_progress', activeJobId: 'j9' },
      { kind: 'in-progress', activeJobId: 'j9' },
    ],
    [409, { code: 'publishing_in_progress' }, { kind: 'busy' }],
    [422, { code: 'idempotency_key_reused' }, { kind: 'key-reused' }],
    [503, { code: 'publish_busy' }, { kind: 'busy' }],
    [503, { code: 'tenant_status_unavailable' }, { kind: 'busy' }],
    [500, null, { kind: 'unknown' }],
    [502, null, { kind: 'unknown' }],
  ];
  for (const [status, body, expected] of refusals) {
    it(`maps ${status} ${JSON.stringify(body)} to ${expected.kind}`, async () => {
      const done = api.publish('m1', 1, 'key-12345');
      http.expectOne('/api/menus/m1/publish').flush(body, { status, statusText: 'Refused' });
      expect(await done).toEqual(expected);
    });
  }

  it('reports a lost answer as unknown, because the request may have arrived', async () => {
    const done = api.publish('m1', 1, 'key-12345');
    http.expectOne('/api/menus/m1/publish').error(new ProgressEvent('error'));
    expect(await done).toEqual({ kind: 'unknown' });
  });
});
