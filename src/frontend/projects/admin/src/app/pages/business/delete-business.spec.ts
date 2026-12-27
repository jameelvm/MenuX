import { signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../../public/i18n/en.json';
import { Access } from '../../core/access';
import { BusinessProfile, BusinessStore } from '../../core/business';
import { BusinessDataApi, DataResult } from '../../core/business-data';
import { I18n } from '../../core/i18n';
import { DeleteBusiness } from './delete-business';

const DELETION = { requestedAt: '2026-12-26T10:00:00Z', eraseAfter: '2027-01-25T10:00:00Z' };
const profile = (over: Partial<BusinessProfile> = {}) =>
  ({
    id: 'b1',
    displayName: 'Café  Nour',
    status: 'active',
    suspended: false,
    deletion: null,
    ...over,
  }) as BusinessProfile;

describe('DeleteBusiness', () => {
  let fixture: ComponentFixture<DeleteBusiness>;
  let requests: string[];
  let result: DataResult<BusinessProfile>;
  let refreshed: number;
  const current = signal<BusinessProfile | null>(null);

  beforeEach(async () => {
    localStorage.clear();
    requests = [];
    refreshed = 0;
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: BusinessStore,
          useValue: {
            current,
            changed: (p: BusinessProfile) => current.set(p),
            refresh: async () => void refreshed++,
          },
        },
        {
          provide: BusinessDataApi,
          useValue: {
            requestDeletion: async (name: string) => (requests.push(name), result),
            cancelDeletion: async () => (requests.push('cancel'), result),
          },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
  });

  async function settle(): Promise<void> {
    await new Promise((done) => setTimeout(done));
    fixture.detectChanges();
  }
  async function open(business: BusinessProfile): Promise<void> {
    current.set(business);
    fixture = TestBed.createComponent(DeleteBusiness);
    fixture.detectChanges();
    await settle();
  }
  const root = () => fixture.nativeElement as HTMLElement;
  const text = () => root().textContent ?? '';
  async function submit(name: string): Promise<void> {
    const input = root().querySelector('input')!;
    input.value = name;
    input.dispatchEvent(new Event('input'));
    root()
      .querySelector('form')!
      .dispatchEvent(new Event('submit', { cancelable: true }));
    await settle();
  }

  it.each(['', 'café  nour', 'Café Nour', 'Café  Nour '])('refuses the name "%s"', async (name) => {
    await open(profile());
    await submit(name);
    expect(requests).toEqual([]);
    expect(text()).toContain("This isn't the exact name");
    expect(root().querySelector('input')!.getAttribute('aria-invalid')).toBe('true');
  });

  it('shows no form to someone who is not an owner of the whole business', async () => {
    TestBed.inject(Access).info.set({
      roles: ['editor'],
      permissions: ['menu.edit'],
      locations: [],
    });
    await open(profile());
    expect(root().querySelector('form')).toBeNull();
    expect(text()).toContain('Only an owner of the whole business can do this.');
  });

  it('asks for the deletion with the exact name, then shows the dates', async () => {
    await open(profile());
    result = { kind: 'done', value: profile({ status: 'pending_deletion', deletion: DELETION }) };
    await submit('Cafe\u0301  Nour'); // the same name, composed differently
    expect(requests).toEqual(['Cafe\u0301  Nour']);
    expect(text()).toContain('Deletion requested');
    expect(text()).toContain('Jan 25, 2027');
    expect(root().querySelector('form')).toBeNull();
  });

  it.each([
    [false, 'active', 'menus come back'],
    [true, 'suspended', 'still suspended'],
  ])('cancels; suspended %s says what came back', async (suspended, status, message) => {
    await open(profile({ status: 'pending_deletion', deletion: DELETION, suspended }));
    expect(text().includes("doesn't lift the suspension")).toBe(suspended);
    result = { kind: 'done', value: profile({ status, suspended }) };
    root().querySelector('button')!.click();
    await settle();
    expect(requests).toEqual(['cancel']);
    expect(text()).toContain(message);
  });

  it('tells someone who is not the owner', async () => {
    await open(profile());
    result = { kind: 'forbidden' };
    await submit('Café  Nour');
    expect(text()).toContain('Only an owner of the whole business');
  });

  it('reads the business again when erasing has started, and then offers nothing', async () => {
    await open(profile({ status: 'pending_deletion', deletion: DELETION }));
    result = { kind: 'erasing' };
    root().querySelector('button')!.click();
    await settle();
    expect(refreshed).toBe(2); // on opening and after the refusal
    current.set(profile({ status: 'deleting', deletion: DELETION }));
    await settle();
    expect(text()).toContain("can't be stopped");
    expect(root().querySelector('button')).toBeNull();
  });
});
