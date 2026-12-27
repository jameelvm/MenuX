import { signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../../public/i18n/en.json';
import { BusinessStore } from '../../core/business';
import { I18n } from '../../core/i18n';
import { BusinessDetail } from './business-detail';

const URL = '/api/platform/businesses/b1';
const answer = (over: object = {}, history: object[] = []) => ({
  business: {
    id: 'b1',
    slug: 'nour',
    displayName: 'Café Nour',
    status: 'active',
    suspendedAt: null,
    deletionRequestedAt: null,
    createdAt: '2026-12-01T10:00:00Z',
    ...over,
  },
  history,
});
const suspended = { status: 'suspended', suspendedAt: '2026-12-27T10:00:00Z' };
const event = { at: '2026-12-27T10:00:00Z', action: 'suspended', by: 'Sasha', reason: 'Unpaid' };

describe('BusinessDetail', () => {
  let fixture: ComponentFixture<BusinessDetail>;
  let http: HttpTestingController;
  let refreshed: number;
  const root = () => fixture.nativeElement as HTMLElement;

  async function settle(): Promise<void> {
    await new Promise((done) => setTimeout(done));
    fixture.detectChanges();
  }

  beforeEach(async () => {
    localStorage.clear();
    refreshed = 0;
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: BusinessStore,
          useValue: { selectedId: signal('b1'), refresh: async () => void refreshed++ },
        },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    const init = TestBed.inject(I18n).init();
    http.expectOne('/i18n/en.json').flush(en);
    await init;
  });

  afterEach(() => http.verify());

  async function open(body: object): Promise<void> {
    fixture = TestBed.createComponent(BusinessDetail);
    fixture.componentRef.setInput('businessId', 'b1');
    fixture.detectChanges();
    http.expectOne(URL).flush(body);
    await settle();
  }

  function type(text: string): void {
    const field = root().querySelector('textarea')!;
    field.value = text;
    field.dispatchEvent(new Event('input'));
  }

  it('asks for a reason and sends nothing without one', async () => {
    await open(answer());
    type('   ');
    root().querySelector<HTMLButtonElement>('button[type=submit]')!.click();
    await settle();
    expect(root().querySelector('#reason-error')!.textContent).toContain('Enter a reason');
    http.expectNone(`${URL}/suspension`);
  });

  it('suspends with the reason and shows who, why and the new state', async () => {
    await open(answer());
    expect(root().textContent).toContain('Only Super Admins see this reason');
    type(' Unpaid ');
    root().querySelector<HTMLButtonElement>('button[type=submit]')!.click();
    const call = http.expectOne(`${URL}/suspension`);
    expect(call.request.method).toBe('POST');
    expect(call.request.body).toEqual({ reason: 'Unpaid' });
    call.flush(answer(suspended, [event]));
    await settle();
    expect(root().querySelector('form')).toBeNull();
    expect(root().querySelector('.suspension-history')!.textContent).toContain('Unpaid');
    expect(root().querySelector('.suspension-history')!.textContent).toContain('Sasha');
    expect(refreshed).toBe(1);
  });

  it('reactivates, and says so when a deletion is still requested', async () => {
    await open(
      answer({
        ...suspended,
        status: 'pending_deletion',
        deletionRequestedAt: '2026-12-26T10:00:00Z',
      }),
    );
    expect(root().textContent).toContain('still waiting for deletion');
    root().querySelector<HTMLButtonElement>('.btn-primary')!.click();
    const call = http.expectOne(`${URL}/suspension`);
    expect(call.request.method).toBe('DELETE');
    call.flush(answer());
    await settle();
    expect(root().querySelector('form')).not.toBeNull();
  });

  it('shows the latest state when another Super Admin was faster', async () => {
    await open(answer());
    type('Mine');
    root().querySelector<HTMLButtonElement>('button[type=submit]')!.click();
    http.expectOne(`${URL}/suspension`).flush({}, { status: 409, statusText: 'Conflict' });
    await settle();
    http.expectOne(URL).flush(answer(suspended, [event]));
    await settle();
    expect(root().querySelector('[role=alert]')!.textContent).toContain('changed');
    expect(root().querySelector('.suspension-history')!.textContent).toContain('Unpaid');
  });

  it('offers no suspension while the business is being erased', async () => {
    await open(answer({ status: 'deleting' }));
    expect(root().querySelector('form')).toBeNull();
    expect(root().querySelector('.btn-primary')).toBeNull();
  });
});
