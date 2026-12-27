import { signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import en from '../../../../public/i18n/en.json';
import { BusinessStore } from '../../core/business';
import { I18n } from '../../core/i18n';
import { LocationsApi } from '../../core/locations';
import { Session } from '../../core/session';
import { Invitation, InviteRequest, Member, StaffApi, StaffResult } from '../../core/staff';
import { stubDialogs } from '../../shared/dialog-testing';
import { EMAIL_CHECK_MS, Staff } from './staff';

const member = (id: string, role: string, locationIds: string[] = []): Member => ({
  membershipId: `m-${id}`,
  userId: id,
  email: `${id}@example.test`,
  displayName: id,
  roles: [role],
  locationIds,
});
const invitation = (over: Partial<Invitation> = {}): Invitation => ({
  id: 'i1',
  email: 'new@example.test',
  roleKey: 'editor',
  locationIds: [],
  status: 'waiting',
  emailStatus: 'sent',
  requestedAt: '2026-12-26T10:00:00Z',
  expiresAt: '2027-01-02T10:00:00Z',
  invitedBy: 'olivia',
  ...over,
});
const LOCATIONS = [
  { id: 'l1', name: 'Downtown' },
  { id: 'l2', name: 'Airport' },
];

describe('Staff', () => {
  let fixture: ComponentFixture<Staff>;
  let members: StaffResult<readonly Member[]>;
  let invitations: Invitation[];
  let calls: unknown[];
  let result: StaffResult<never>;
  const businesses = {
    current: signal(null),
    businesses: signal<unknown>([{}]),
    clear: () => void calls.push('clear'),
    refresh: async () => void calls.push('refresh'),
  };

  beforeEach(async () => {
    stubDialogs();
    localStorage.clear();
    calls = [];
    invitations = [];
    result = { kind: 'done', value: undefined as never };
    const act =
      (name: string) =>
      async (value: unknown): Promise<unknown> => (calls.push([name, value]), result);
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: BusinessStore, useValue: businesses },
        { provide: LocationsApi, useValue: { list: async () => LOCATIONS } },
        {
          provide: StaffApi,
          useValue: {
            members: async () => members,
            invitations: async () => ({ kind: 'done', value: invitations }),
            invite: async (request: InviteRequest) => {
              calls.push(['invite', request]);
              return result.kind === 'done' ? { kind: 'done', value: invitation(request) } : result;
            },
            resend: act('resend'),
            cancel: act('cancel'),
            removeAccess: act('remove'),
            changeRole: async (id: string, role: string) => (
              calls.push(['role', id, role]),
              result
            ),
          },
        },
      ],
    });
    TestBed.inject(Session).me.set({ id: 'olivia', email: 'o@example.test', displayName: 'O' });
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
  async function open(...list: Member[]): Promise<void> {
    members = { kind: 'done', value: list };
    fixture = TestBed.createComponent(Staff);
    document.body.append(fixture.nativeElement);
    fixture.detectChanges();
    await settle();
  }
  function button(label: string, within: ParentNode = root()): HTMLButtonElement | undefined {
    return [...within.querySelectorAll('button')].find((b) => b.textContent!.trim() === label);
  }
  const row = (name: string) =>
    [...root().querySelectorAll('li.location-row')].find((r) => r.textContent!.includes(name))!;
  async function fillInvite(email: string): Promise<void> {
    button('+ Invite someone')!.click();
    await settle();
    expect(text()).not.toContain('People with access'); // the form is in the page, in place of the lists
    const input = root().querySelector<HTMLInputElement>('#invite-email')!;
    input.value = email;
    input.dispatchEvent(new Event('input'));
    await settle();
  }
  async function submit(): Promise<void> {
    root()
      .querySelector('adm-invite-form form')!
      .dispatchEvent(new Event('submit', { cancelable: true }));
    await settle();
    await settle();
  }

  it('lists people and waiting invitations with role, locations and email state', async () => {
    invitations = [
      invitation({ locationIds: ['l1', 'gone'], emailStatus: 'failed' }),
      invitation({ id: 'i2', email: 'late@example.test', status: 'expired' }),
    ];
    await open(member('olivia', 'owner'), member('adam', 'staff', ['l2']));
    expect(row('adam').textContent).toContain('Location staff');
    expect(row('adam').textContent).toContain('Airport');
    expect(row('olivia').textContent).toContain('All locations');
    expect(row('new@').textContent).toContain('another location');
    expect(row('new@').textContent).toContain('Email not sent yet');
    expect(row('late@').textContent).toContain('Link expired');
  });

  it('sends an invitation for all locations by default', async () => {
    await open(member('olivia', 'owner'));
    await fillInvite(' new@example.test ');
    await submit();
    expect(calls).toEqual([
      ['invite', { email: 'new@example.test', roleKey: 'editor', locationIds: [] }],
    ]);
    expect(text()).toContain('The invitation for new@example.test is on its way.');
    expect(root().querySelector('adm-invite-form')).toBeNull();
    expect(text()).toContain('People with access');
  });

  it('never sends "no location chosen", which would mean all of them', async () => {
    await open(member('olivia', 'admin', ['l1', 'l2']));
    await fillInvite('new@example.test');
    expect(text()).not.toContain('Owner');
    await submit();
    expect(calls).toEqual([]);
    expect(text()).toContain('Choose at least one location.');
    root().querySelector<HTMLInputElement>('.invite-locations input')!.click();
    await settle();
    await submit();
    expect(calls).toEqual([
      ['invite', { email: 'new@example.test', roleKey: 'editor', locationIds: ['l1'] }],
    ]);
  });

  it('keeps the form with the reason when the invitation is refused or the address is wrong', async () => {
    await open(member('olivia', 'owner'));
    await fillInvite('nobody');
    await submit();
    expect(calls).toEqual([]);
    expect(text()).toContain('Enter a valid email address.');
    button('Cancel')!.click();
    await settle();
    expect(text()).toContain('People with access');
    await fillInvite('new@example.test');
    result = { kind: 'already-invited' };
    await submit();
    expect(root().querySelector<HTMLInputElement>('#invite-email')!.value).toBe('new@example.test');
    expect(text()).toContain('already has an invitation');
  });

  it('sends again and cancels; a refusal is explained', async () => {
    invitations = [invitation()];
    await open(member('olivia', 'owner'));
    button('Send again')!.click();
    await settle();
    expect(text()).toContain('The old link no longer works.');
    result = { kind: 'too-soon' };
    button('Send again')!.click();
    await settle();
    expect(root().querySelector('[role=alert].notice')!.textContent).toContain('Wait a minute');
    result = { kind: 'done', value: undefined as never };
    button('Cancel invitation')!.click();
    await settle();
    expect(calls).toEqual([
      ['resend', 'i1'],
      ['resend', 'i1'],
      ['cancel', 'i1'],
    ]);
  });

  it('shows by itself when the email was sent, and stops reading then', async () => {
    invitations = [invitation({ emailStatus: 'sending' })];
    await open(member('olivia', 'owner'));
    expect(row('new@').textContent).toContain('Sending email');
    const read = vi.spyOn(TestBed.inject(StaffApi), 'invitations');
    invitations = [invitation()];
    await new Promise((done) => setTimeout(done, EMAIL_CHECK_MS + 50));
    fixture.detectChanges();
    expect(row('new@').textContent).toContain('Email sent');
    expect(read).toHaveBeenCalledTimes(1);
    fixture.destroy();
  }, 10_000);

  it('changes the role of someone who already joined, in the page', async () => {
    await open(member('olivia', 'owner'), member('adam', 'editor', ['l1']));
    expect(button('Change role', row('olivia'))).toBeUndefined(); // the only owner
    button('Change role', row('adam'))!.click();
    await settle();
    expect(text()).not.toContain('People with access');
    const choose = (role: string) =>
      root().querySelector<HTMLInputElement>(`input[value=${role}]`)!;
    expect(choose('editor').checked).toBe(true);
    choose('owner').click();
    await settle();
    expect(text()).toContain('gets all locations');
    result = { kind: 'forbidden' };
    button('Save')!.click();
    await settle();
    expect(text()).toContain("You can't change the staff");
    result = { kind: 'done', value: undefined as never };
    members = { kind: 'done', value: [member('olivia', 'owner'), member('adam', 'owner')] };
    button('Save')!.click();
    await settle();
    await settle();
    expect(calls.at(-1)).toEqual(['role', 'm-adam', 'owner']);
    expect(text()).toContain('adam now has the role Owner.');
    expect(row('adam').textContent).toContain('Owner');
  });

  it('sends nothing when the role stays, warns about your own, and offers admins no owner', async () => {
    await open(member('olivia', 'admin'), member('oscar', 'owner'), member('adam', 'editor'));
    expect(button('Change role', row('oscar'))).toBeUndefined();
    button('Change role', row('olivia'))!.click();
    await settle();
    expect(text()).toContain('your own role');
    expect(root().querySelector('input[value=owner]')).toBeNull();
    button('Save')!.click();
    await settle();
    expect(calls).toEqual([]);
    expect(text()).toContain('People with access');
  });

  it('removes someone only after the question', async () => {
    await open(member('olivia', 'owner'), member('adam', 'editor'));
    button('Remove access', row('adam'))!.click();
    await settle();
    expect(calls).toEqual([]);
    expect(text()).toContain('Remove access for adam?');
    root().querySelector<HTMLButtonElement>('.confirm-button')!.click();
    await settle();
    expect(calls).toEqual([['remove', 'm-adam']]);
    expect(text()).toContain('adam no longer has access.');
  });

  it('leaves the business after removing yourself', async () => {
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await open(member('olivia', 'owner'), member('oscar', 'owner'));
    button('Remove access', row('olivia'))!.click();
    await settle();
    expect(text()).toContain('You are removing yourself.');
    root().querySelector<HTMLButtonElement>('.confirm-button')!.click();
    await settle();
    expect(calls).toEqual([['remove', 'm-olivia'], 'clear']);
    expect(navigate).toHaveBeenCalledWith(['/businesses']);
  });

  it('offers nothing the API would refuse: the only owner, and owners for an admin', async () => {
    await open(member('olivia', 'owner'), member('adam', 'editor'));
    expect(button('Remove access', row('olivia'))).toBeUndefined();
    expect(row('olivia').textContent).toContain("The only owner can't be removed");
    invitations = [invitation({ roleKey: 'owner' })];
    await open(member('olivia', 'admin'), member('oscar', 'owner'), member('omar', 'owner'));
    expect(button('Remove access', row('oscar'))).toBeUndefined();
    expect(button('Send again')).toBeUndefined();
  });

  it('tells someone who may not manage staff, and offers a retry after a failure', async () => {
    fixture = TestBed.createComponent(Staff);
    members = { kind: 'forbidden' };
    fixture.detectChanges();
    await settle();
    expect(text()).toContain('Only owners and admins');
    expect(button('+ Invite someone')).toBeUndefined();
    members = { kind: 'failed' };
    fixture = TestBed.createComponent(Staff);
    fixture.detectChanges();
    await settle();
    members = { kind: 'done', value: [member('olivia', 'owner')] };
    button('Try again')!.click();
    await settle();
    expect(row('olivia')).toBeTruthy();
  });
});
