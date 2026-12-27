import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import en from '../../../public/i18n/en.json';
import { BusinessStore, BusinessSummary } from '../core/business';
import { I18n } from '../core/i18n';
import { MyInvitation, StaffApi } from '../core/staff';
import { BusinessPicker } from './business-picker';

const business = (n: number): BusinessSummary => ({
  id: `b${n}`,
  slug: `place-${n}`,
  displayName: `Place ${n}`,
  status: 'active',
});

describe('BusinessPicker', () => {
  let fixture: ComponentFixture<BusinessPicker>;

  const element = () => fixture.nativeElement as HTMLElement;
  const rows = () => element().querySelectorAll('.choice');
  const title = () => element().querySelector('h1')!.textContent!.trim();
  const createButton = () => element().querySelector<HTMLButtonElement>('.page-header button')!;

  async function show(count: number, invitations: MyInvitation[] = []): Promise<void> {
    const list = Array.from({ length: count }, (_, i) => business(i + 1));
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: StaffApi,
          useValue: { mine: async () => ({ kind: 'done', value: invitations }) },
        },
        {
          provide: BusinessStore,
          useValue: {
            businesses: signal(list),
            selectedId: signal(null),
            lostAccess: signal(false),
          },
        },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
    fixture = TestBed.createComponent(BusinessPicker);
    document.body.append(fixture.nativeElement);
    await fixture.whenStable();
    fixture.detectChanges();
  }

  async function type(text: string): Promise<void> {
    const box = element().querySelector<HTMLInputElement>('#business-search')!;
    box.value = text;
    box.dispatchEvent(new Event('input'));
    await fixture.whenStable();
  }

  it('shows the form in place of the list, and the list again after Cancel', async () => {
    await show(20);
    createButton().click();
    await fixture.whenStable();
    expect(title()).toBe('Create a business');
    expect(rows()).toHaveLength(0);
    expect(document.activeElement?.id).toBe('displayName');

    element().querySelector<HTMLButtonElement>('.card-footer button[type="button"]')!.click();
    await fixture.whenStable();
    expect(title()).toBe('Choose a business');
    expect(rows()).toHaveLength(20);
    expect(document.activeElement).toBe(createButton());
  });

  it('opens the form directly for someone without a business', async () => {
    await show(0);
    expect(element().querySelector('form')).not.toBeNull();
    expect(element().textContent).toContain("You don't belong to a business yet.");
  });

  it('shows an invitation first to someone without a business', async () => {
    const invitation = { id: 'i1', roleKey: 'editor', invitedBy: 'Olivia', locations: [] };
    await show(0, [{ ...invitation, businessName: 'Palm Court' }]);
    expect(element().querySelector('form')).toBeNull();
    expect(element().textContent).toContain("You're invited to a business.");
    expect(element().textContent).toContain('Accept and join');
    createButton().click();
    await fixture.whenStable();
    expect(element().querySelector('form')).not.toBeNull();
    expect(element().querySelector('.card-footer button[type="button"]')).not.toBeNull();
  });

  it('offers a search only for a long list', async () => {
    await show(8);
    expect(element().querySelector('#business-search')).toBeNull();
  });

  it('finds a business by its name or web address name', async () => {
    await show(12);
    await type(' PLACE 12 ');
    expect(rows()).toHaveLength(1);
    await type('place-7');
    expect(rows()).toHaveLength(1);
    await type('nothing');
    expect(rows()).toHaveLength(0);
    expect(element().textContent).toContain('No businesses match “nothing”.');
  });
});
