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
    [409, { code: 'publication_changed' }, { kind: 'publication-changed' }],
    [409, { code: 'menu_not_live' }, { kind: 'not-live' }],
    [409, { code: 'version_cleaned_up' }, { kind: 'version-not-found' }],
    [409, { code: 'version_already_live' }, { kind: 'already-live' }],
    [409, { code: 'menu_being_archived' }, { kind: 'being-archived' }],
    [404, { code: 'version_not_found' }, { kind: 'version-not-found' }],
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

  it('sends a restore and a take-offline with the publication the person saw', async () => {
    const rollback = api.rollback('m1', 3, 9, 'key-12345');
    const first = http.expectOne('/api/menus/m1/rollback');
    expect(first.request.method).toBe('POST');
    expect(first.request.body).toEqual({ publishNumber: 3, expectedPointerRevision: 9 });
    expect(first.request.headers.get('Idempotency-Key')).toBe('key-12345');
    first.flush({ jobId: 'j1', type: 'ROLLBACK' }, { status: 202, statusText: 'Accepted' });
    expect((await rollback).kind).toBe('started');

    const unpublish = api.unpublish('m1', 9, 'key-67890');
    const second = http.expectOne('/api/menus/m1/unpublish');
    expect(second.request.body).toEqual({ expectedPointerRevision: 9 });
    expect(second.request.headers.get('Idempotency-Key')).toBe('key-67890');
    second.flush({ jobId: 'j2', type: 'UNPUBLISH' }, { status: 202, statusText: 'Accepted' });
    expect((await unpublish).kind).toBe('started');
  });

  it('reads the version history page by page', async () => {
    const first = api.versions('m1', null);
    http.expectOne('/api/menus/m1/versions').flush({ versions: [], nextCursor: '21' });
    expect((await first).nextCursor).toBe('21');
    const next = api.versions('m1', '21');
    http.expectOne('/api/menus/m1/versions?cursor=21').flush({ versions: [], nextCursor: null });
    expect((await next).nextCursor).toBeNull();
  });
});
