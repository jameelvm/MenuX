import { provideHttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Access, AccessInfo } from './access';

describe('Access', () => {
  let access: Access;
  const have = (info: Partial<AccessInfo>) =>
    access.info.set({ roles: [], permissions: [], locations: [], ...info });

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient()] });
    access = TestBed.inject(Access);
  });

  it('shows everything while the access is unknown, because the API decides', () => {
    expect(access.can('tenant.delete')).toBe(true);
    expect(access.canEverywhere('tenant.delete')).toBe(true);
    expect(access.canAt('menu.edit', [])).toBe(true);
  });

  it('follows the permissions', () => {
    have({ permissions: ['menu.edit'] });
    expect(access.can('menu.edit')).toBe(true);
    expect(access.can('menu.publish')).toBe(false);
    expect(access.canAt('menu.edit', [])).toBe(true);
    expect(access.canAt('menu.publish', ['l1'])).toBe(false);
  });

  it('limits someone with some locations to things that belong only to those', () => {
    have({ permissions: ['menu.edit'], locations: [{ id: 'l1', name: 'Downtown' }] });
    expect(access.canEverywhere('menu.edit')).toBe(false);
    expect(access.canAt('menu.edit', ['l1'])).toBe(true);
    expect(access.canAt('menu.edit', ['l1', 'l2'])).toBe(false);
    expect(access.canAt('menu.edit', [])).toBe(false); // no locations = the whole business
  });
});
