import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { LocationsApi } from './locations';

describe('LocationsApi', () => {
  let api: LocationsApi;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(LocationsApi);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('creates without a currency', async () => {
    const done = api.create({
      slug: 'downtown',
      name: 'Downtown',
      locationType: null,
      timezone: 'Asia/Dubai',
      priceDisplay: { taxInclusive: null, priceNote: null },
    });
    const req = http.expectOne('/api/locations');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({
      slug: 'downtown',
      name: 'Downtown',
      locationType: null,
      timezone: 'Asia/Dubai',
      priceDisplay: { taxInclusive: null, priceNote: null },
    });
    req.flush({ id: 'l1' }, { status: 201, statusText: 'Created' });
    expect((await done).kind).toBe('saved');
  });

  it('deactivates and reactivates by sending only the status', async () => {
    const off = api.setStatus('l1', 'inactive');
    const req = http.expectOne('/api/locations/l1');
    expect(req.request.method).toBe('PUT');
    expect(req.request.body).toEqual({ status: 'inactive' });
    req.flush({ id: 'l1', status: 'inactive' });
    await off;
    const on = api.setStatus('l1', 'active');
    const again = http.expectOne('/api/locations/l1');
    expect(again.request.body).toEqual({ status: 'active' });
    again.flush({ id: 'l1', status: 'active' });
    expect((await on).kind).toBe('saved');
  });

  it('maps a taken slug, a missing permission and field errors', async () => {
    const taken = api.create({
      slug: 'a-b',
      name: 'A',
      locationType: null,
      timezone: 'Asia/Dubai',
      priceDisplay: { taxInclusive: null, priceNote: null },
    });
    http
      .expectOne('/api/locations')
      .flush({ title: 'taken' }, { status: 409, statusText: 'Conflict' });
    expect((await taken).kind).toBe('conflict');

    const forbidden = api.update('l1', {
      name: 'A',
      locationType: '',
      timezone: 'Asia/Dubai',
      priceDisplay: { taxInclusive: null, priceNote: null },
    });
    http.expectOne('/api/locations/l1').flush(null, { status: 403, statusText: 'Forbidden' });
    expect((await forbidden).kind).toBe('forbidden');

    const invalid = api.update('l1', {
      name: '',
      locationType: '',
      timezone: 'x',
      priceDisplay: { taxInclusive: null, priceNote: null },
    });
    http
      .expectOne('/api/locations/l1')
      .flush(
        { errors: { name: ['1–100 characters.'] } },
        { status: 400, statusText: 'Bad Request' },
      );
    expect(await invalid).toEqual({ kind: 'invalid', errors: { name: ['1–100 characters.'] } });
  });

  it('treats a location outside the member access as not found', async () => {
    const done = api.get('l9');
    http.expectOne('/api/locations/l9').flush(null, { status: 404, statusText: 'Not Found' });
    expect(await done).toBeNull();
  });
});
