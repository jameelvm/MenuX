import { HttpErrorResponse, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { toSaveFailure } from './catalog';
import { MediaApi, MediaAsset, UploadError, renditionUrl } from './media';

const asset = (status: MediaAsset['status'], extra: Partial<MediaAsset> = {}): MediaAsset => ({
  id: 'a1',
  status,
  contentType: 'image/jpeg',
  bytes: 3,
  width: null,
  height: null,
  renditions: [],
  rejectReason: null,
  createdAt: '',
  updatedAt: '',
  ...extra,
});

/** Lets pending promise callbacks run so the next request is issued. */
const flushMicrotasks = () => new Promise((resolve) => setTimeout(resolve));

describe('MediaApi', () => {
  let media: MediaApi;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    media = TestBed.inject(MediaApi);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('uploads: start, PUT the file with the signed headers, then confirm', async () => {
    const file = new File([new Uint8Array([1, 2, 3])], 'dish.jpg', { type: 'image/jpeg' });
    const progress: number[] = [];
    const done = media.upload(file, (f) => progress.push(f));

    const start = http.expectOne('/api/media/uploads');
    expect(start.request.method).toBe('POST');
    expect(start.request.body).toEqual({ contentType: 'image/jpeg', bytes: 3 });
    start.flush({
      asset: asset('awaiting_upload'),
      uploadUrl: '/s3/bucket/key?X-Amz-Signature=x',
      method: 'PUT',
      headers: { 'Content-Type': 'image/jpeg' },
      expiresAt: '',
    });
    await flushMicrotasks();

    const put = http.expectOne('/s3/bucket/key?X-Amz-Signature=x');
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toBe(file);
    expect(put.request.headers.get('Content-Type')).toBe('image/jpeg');
    put.flush(null);
    await flushMicrotasks();

    const complete = http.expectOne('/api/media/a1/complete');
    expect(complete.request.method).toBe('POST');
    complete.flush(asset('pending'));

    expect((await done).status).toBe('pending');
    expect(progress.at(-1)).toBe(1);
  });

  it('refuses unsupported types and large files before calling the API', async () => {
    const gif = new File(['x'], 'a.gif', { type: 'image/gif' });
    await expect(media.upload(gif, () => {})).rejects.toEqual(new UploadError('type'));
    const big = new File([new Uint8Array(10 * 1024 * 1024 + 1)], 'a.jpg', { type: 'image/jpeg' });
    await expect(media.upload(big, () => {})).rejects.toEqual(new UploadError('size'));
  });

  it('reports the storage limit', async () => {
    const file = new File(['x'], 'a.png', { type: 'image/png' });
    const done = media.upload(file, () => {});
    http
      .expectOne('/api/media/uploads')
      .flush({ code: 'storage_limit_reached' }, { status: 409, statusText: 'Conflict' });
    await expect(done).rejects.toMatchObject({ reason: 'quota' });
  });

  it('treats 404 as a missing image and caches it', async () => {
    const first = media.get('gone');
    http.expectOne('/api/media/gone').flush(null, { status: 404, statusText: 'Not Found' });
    expect(await first).toBe('missing');
    expect(await media.get('gone')).toBe('missing');
  });

  it('picks the smallest rendition wide enough, else the largest', () => {
    const ready = asset('ready', {
      renditions: [
        { width: 1200, height: 900, url: '/big.webp' },
        { width: 400, height: 300, url: '/small.webp' },
      ],
    });
    expect(renditionUrl(ready, 120)).toBe('/small.webp');
    expect(renditionUrl(ready, 800)).toBe('/big.webp');
    expect(renditionUrl(ready, 2000)).toBe('/big.webp');
  });
});

describe('catalog save failures', () => {
  const error = (status: number, body: unknown) => new HttpErrorResponse({ status, error: body });

  it('maps validation errors, version conflicts and missing items', () => {
    expect(toSaveFailure(error(400, { errors: { price: ['Required'] } }))).toEqual({
      kind: 'invalid',
      errors: { price: ['Required'] },
    });
    expect(toSaveFailure(error(409, { code: 'version_conflict', currentVersion: 4 }))).toEqual({
      kind: 'conflict',
      currentVersion: 4,
    });
    expect(toSaveFailure(error(404, null))).toEqual({ kind: 'not-found' });
    expect(toSaveFailure(error(500, null))).toEqual({ kind: 'failed' });
  });
});
