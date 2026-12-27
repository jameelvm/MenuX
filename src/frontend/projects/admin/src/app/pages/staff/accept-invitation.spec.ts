import { Location } from '@angular/common';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, provideRouter } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import en from '../../../../public/i18n/en.json';
import { BusinessStore } from '../../core/business';
import { I18n } from '../../core/i18n';
import { Session, SessionState } from '../../core/session';
import { InvitationDetails, StaffApi, StaffResult } from '../../core/staff';
import { AcceptInvitation } from './accept-invitation';

const KEY = 'menux.admin.invitation';
const details = (over: Partial<InvitationDetails> = {}): InvitationDetails => ({
  tenantId: 'b2',
  businessName: 'Café Nour',
  roleKey: 'staff',
  invitedBy: 'Olivia',
  locations: ['Downtown', 'Airport'],
  alreadyAccepted: false,
  ...over,
});

describe('AcceptInvitation', () => {
  let fixture: ComponentFixture<AcceptInvitation>;
  let calls: unknown[];
  let viewed: StaffResult<InvitationDetails>;
  let accepted: StaffResult<InvitationDetails>;
  const fragment = new BehaviorSubject<string | null>(null);
  const state = signal<SessionState>('signed-in');

  beforeEach(async () => {
    localStorage.clear();
    sessionStorage.clear();
    calls = [];
    state.set('signed-in');
    viewed = { kind: 'done', value: details() };
    accepted = viewed;
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: ActivatedRoute, useValue: { fragment } },
        {
          provide: Session,
          useValue: {
            state,
            me: signal({ id: 'u1', email: 'adam@example.test', displayName: 'Adam' }),
            load: async () => state(),
            signIn: (url: string) => void calls.push(['signIn', url]),
            signOut: () => void calls.push('signOut'),
          },
        },
        {
          provide: BusinessStore,
          useValue: {
            businesses: signal([]),
            select: async (id: string) => (calls.push(['select', id]), true),
          },
        },
        {
          provide: StaffApi,
          useValue: {
            view: async (token: string) => (calls.push(['view', token]), viewed),
            accept: async (token: string) => (calls.push(['accept', token]), accepted),
          },
        },
      ],
    });
    vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockImplementation(async (url) => {
      calls.push(['go', url]);
      return true;
    });
    const init = TestBed.inject(I18n).init();
    TestBed.inject(HttpTestingController).expectOne('/i18n/en.json').flush(en);
    await init;
  });

  const root = () => fixture.nativeElement as HTMLElement;
  const text = () => (root().textContent ?? '').replace(/[\u2068\u2069]/g, '');
  async function settle(): Promise<void> {
    await new Promise((done) => setTimeout(done));
    fixture.detectChanges();
  }
  async function open(code: string | null): Promise<void> {
    fragment.next(code);
    fixture = TestBed.createComponent(AcceptInvitation);
    fixture.detectChanges();
    await settle();
  }
  const click = async () => {
    root().querySelector<HTMLButtonElement>('.btn-block')!.click();
    await settle();
  };

  it('shows the invitation, joins only on Accept, then opens the business', async () => {
    const replace = vi.spyOn(TestBed.inject(Location), 'replaceState');
    await open('code-1');
    expect(replace).toHaveBeenCalledWith('/invitation');
    expect(calls).toEqual([['view', 'code-1']]);
    expect(text()).toContain('Join Café Nour');
    expect(text()).toContain('Olivia invited you.');
    expect(text()).toContain('Location staff');
    expect(text()).toContain('Downtown and Airport');
    expect(text()).toContain('adam@example.test');
    await click();
    expect(calls.slice(1)).toEqual([
      ['accept', 'code-1'],
      ['select', 'b2'],
      ['go', '/home'],
    ]);
    expect(sessionStorage.getItem(KEY)).toBeNull();
  });

  it('keeps the code while the person signs in', async () => {
    state.set('signed-out');
    await open('code-1');
    expect(calls).toEqual([]);
    expect(text()).toContain('create an account');
    await click();
    expect(calls).toEqual([['signIn', '/invitation']]);
    state.set('signed-in');
    await open(null); // back from signing in, without the code in the address
    expect(calls[1]).toEqual(['view', 'code-1']);
  });

  it('uses the newest link opened in the same tab', async () => {
    await open('code-1');
    fragment.next('code-2');
    fixture.detectChanges();
    await settle();
    expect(calls).toEqual([
      ['view', 'code-1'],
      ['view', 'code-2'],
    ]);
  });

  it('asks another person to sign out', async () => {
    viewed = { kind: 'other-person' };
    await open('code-1');
    expect(text()).toContain("You're signed in as adam@example.test");
    await click();
    expect(calls[1]).toBe('signOut');
  });

  it.each([
    ['expired', 'has expired', false],
    ['not-valid', 'no longer works', false],
    ['already-member', 'already have access', false],
    ['business-unavailable', "isn't available right now", true],
  ] as const)('explains %s', async (kind, message, kept) => {
    viewed = { kind };
    await open('code-1');
    expect(text()).toContain(message);
    expect(sessionStorage.getItem(KEY) !== null).toBe(kept);
  });

  it('lets the person try again when no answer came', async () => {
    accepted = { kind: 'failed' };
    await open('code-1');
    await click();
    expect(text()).toContain('Something went wrong');
    expect(text()).toContain('Join Café Nour');
    accepted = viewed;
    await click();
    expect(calls.at(-1)).toEqual(['go', '/home']);
  });

  it('says so when the page is opened without a link or was accepted before', async () => {
    await open(null);
    expect(text()).toContain('Open the link in your invitation email');
    viewed = { kind: 'done', value: details({ alreadyAccepted: true, locations: [] }) };
    await open('code-1');
    expect(text()).toContain('You already joined');
    expect(text()).toContain('All locations');
    await click();
    expect(calls.some((c) => Array.isArray(c) && c[0] === 'accept')).toBe(false);
  });
});
