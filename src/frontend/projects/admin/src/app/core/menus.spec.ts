import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MenusApi } from './menus';

describe('MenusApi', () => {
  let api: MenusApi;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(MenusApi);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('moves an item to another section after a given item', async () => {
    const done = api.moveItem('m1', 's1', 'i1', 's2', 'i9', 4);
    const req = http.expectOne('/api/menus/m1/sections/s1/items/i1/move');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toEqual({ toSectionId: 's2', afterItemId: 'i9', draftVersion: 4 });
    req.flush({ id: 'm1' });
    expect((await done).kind).toBe('saved');
  });

  it('moves a section to the top with a null afterSectionId', async () => {
    const done = api.moveSection('m1', 's1', null, 2);
    const req = http.expectOne('/api/menus/m1/sections/s1/move');
    expect(req.request.body).toEqual({ afterSectionId: null, draftVersion: 2 });
    req.flush({ id: 'm1' });
    await done;
  });

  it('sends the draft version as a query parameter on removal', async () => {
    const done = api.removeItem('m1', 's1', 'i1', 7);
    const req = http.expectOne('/api/menus/m1/sections/s1/items/i1?draftVersion=7');
    expect(req.request.method).toBe('DELETE');
    req.flush({ id: 'm1' });
    await done;
  });

  it('archives and restores through their own endpoints', async () => {
    const archive = api.setStatus('m1', 'archived', 1);
    http.expectOne('/api/menus/m1/archive').flush({ id: 'm1' });
    await archive;
    const restore = api.setStatus('m1', 'draft', 2);
    http.expectOne('/api/menus/m1/restore').flush({ id: 'm1' });
    await restore;
  });

  it('reports a version conflict and a missing permission', async () => {
    const conflict = api.setSoldOut('m1', 's1', 'i1', true, 3);
    http
      .expectOne('/api/menus/m1/sections/s1/items/i1/sold-out')
      .flush(
        { code: 'version_conflict', currentVersion: 4 },
        { status: 409, statusText: 'Conflict' },
      );
    expect((await conflict).kind).toBe('conflict');

    const forbidden = api.setLocations('m1', ['l1'], 3);
    http.expectOne('/api/menus/m1/locations').flush(null, { status: 403, statusText: 'Forbidden' });
    expect((await forbidden).kind).toBe('forbidden');
  });

  it('lists the placements of an item', async () => {
    const done = api.placementsOf('i1');
    http.expectOne('/api/menus/placements?itemId=i1').flush({ placements: [] });
    expect(await done).toEqual([]);
  });

  it('tells a live menu and a running job apart from an edit conflict when archiving (D6-6)', async () => {
    for (const [code, kind] of [
      ['menu_live', 'menu-live'],
      ['publishing_in_progress', 'publishing'],
      ['version_conflict', 'conflict'],
    ]) {
      const done = api.setStatus('m1', 'archived', 1);
      http
        .expectOne('/api/menus/m1/archive')
        .flush({ code }, { status: 409, statusText: 'Conflict' });
      expect((await done).kind).toBe(kind);
    }
  });
});
