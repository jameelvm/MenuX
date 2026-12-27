import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import en from '../../../../public/i18n/en.json';
import { BusinessStore } from '../../core/business';
import { I18n } from '../../core/i18n';
import { MyInvitations } from '../../core/my-invitations';
import { MyInvitation, StaffApi } from '../../core/staff';
import { WaitingInvitations } from './waiting-invitations';

const invitation: MyInvitation = {
  id: 'i1',
  businessName: 'Palm Court',
  roleKey: 'editor',
  invitedBy: 'Olivia',
  locations: ['Riverside'],
};

describe('WaitingInvitations', () => {
  let fixture: ComponentFixture<WaitingInvitations>;
  let mine: MyInvitation[];
  let answer: unknown;
  let calls: unknown[];

  const element = () => fixture.nativeElement as HTMLElement;

  async function show(...invitations: MyInvitation[]): Promise<void> {
    mine = invitations;
    calls = [];
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        {
          provide: StaffApi,
          useValue: {
            mine: async () => ({ kind: 'done', value: mine }),
            acceptMine: async (id: string) => (calls.push(['accept', id]), answer),
          },
        },
        {
          provide: BusinessStore,
          useValue: {
            businesses: signal([]),
            select: async (id: string) => (calls.push(['select', id]), true),
          },
        },
        { provide: Router, useValue: { navigateByUrl: async (url: string) => calls.push(url) } },
      ],
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
    await TestBed.inject(MyInvitations).load();
    fixture = TestBed.createComponent(WaitingInvitations);
    await fixture.whenStable();
  }

  async function accept(): Promise<void> {
    element().querySelector('button')!.click();
    await new Promise((resolve) => setTimeout(resolve));
    await fixture.whenStable();
  }

  it('is not there without an invitation', async () => {
    await show();
    expect(element().hidden).toBe(true);
  });

  it('shows who invited, role and locations, and joins only after the click', async () => {
    await show(invitation);
    const text = element().textContent!.replace(/[\u2068\u2069]/g, '');
    for (const part of ['Join Palm Court', 'Olivia invited you.', 'Menu editor', 'Riverside']) {
      expect(text).toContain(part);
    }
    expect(calls).toEqual([]);
    answer = { kind: 'done', value: { tenantId: 't1' } };
    mine = [];
    await accept();
    expect(calls).toEqual([['accept', 'i1'], ['select', 't1'], '/home']);
    expect(element().hidden).toBe(true);
  });

  it('says when an invitation no longer works, and takes it away', async () => {
    await show(invitation);
    answer = { kind: 'not-valid' };
    mine = [];
    await accept();
    expect(element().hidden).toBe(false);
    expect(element().textContent).toContain('This invitation no longer works.');
    expect(element().querySelector('button')).toBeNull();
    expect(calls).toEqual([['accept', 'i1']]);
  });
});
