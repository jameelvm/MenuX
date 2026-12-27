import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { BusinessDataApi } from './business-data';

describe('BusinessDataApi', () => {
  let api: BusinessDataApi;
  let backend: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(BusinessDataApi);
    backend = TestBed.inject(HttpTestingController);
  });
  afterEach(() => backend.verify());

  it('uses the export and deletion endpoints', async () => {
    const calls: [string, string, () => Promise<unknown>, unknown][] = [
      ['GET', '/api/tenant/exports', () => api.exports(), null],
      ['POST', '/api/tenant/exports', () => api.requestExport(), null],
      ['POST', '/api/tenant/exports/e1/link', () => api.exportLink('e1'), null],
      [
        'PUT',
        '/api/tenant/deletion',
        () => api.requestDeletion('Café  1'),
        { businessName: 'Café  1' },
      ],
      ['DELETE', '/api/tenant/deletion', () => api.cancelDeletion(), null],
    ];
    for (const [method, url, call, body] of calls) {
      const result = call();
      const request = backend.expectOne({ method, url });
      expect(request.request.body).toEqual(body);
      request.flush({ id: 'x' });
      expect(await result).toEqual({ kind: 'done', value: { id: 'x' } });
    }
  });

  it.each([
    [403, {}, 'forbidden'],
    [404, {}, 'gone'],
    [409, { code: 'deletion_started' }, 'erasing'],
    [409, { code: 'export_expired' }, 'gone'],
    [409, { code: 'export_not_ready' }, 'failed'],
    [400, { errors: { businessName: ['x'] } }, 'name'],
    [400, {}, 'failed'],
    [500, null, 'failed'],
  ])('maps %i %o to %s', async (status, body, kind) => {
    const result = api.cancelDeletion();
    backend.expectOne('/api/tenant/deletion').flush(body, { status, statusText: 'Error' });
    expect(await result).toEqual({ kind });
  });
});
