import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, firstValueFrom } from 'rxjs';
import { withoutBusiness } from './http-context';

/** The system roles, from most to fewest rights. */
export const ROLES = ['owner', 'admin', 'editor', 'staff'] as const;
export type RoleKey = (typeof ROLES)[number];

export const isRole = (key: string): key is RoleKey => (ROLES as readonly string[]).includes(key);

/** Someone with access to the business. No `locationIds` = every location. */
export interface Member {
  readonly membershipId: string;
  readonly userId: string;
  readonly email: string;
  readonly displayName: string;
  readonly roles: readonly string[];
  readonly locationIds: readonly string[];
}

/** An invitation nobody accepted yet. `failed`: the email couldn't be sent within five minutes. */
export interface Invitation {
  readonly id: string;
  readonly email: string;
  readonly roleKey: string;
  readonly locationIds: readonly string[];
  readonly status: 'waiting' | 'expired';
  readonly emailStatus: 'sending' | 'sent' | 'failed';
  readonly requestedAt: string;
  readonly expiresAt: string;
  readonly invitedBy: string | null;
}

export interface InviteRequest {
  readonly email: string;
  readonly roleKey: string;
  readonly locationIds: readonly string[];
}

/** What the invited person sees. No `locations` = the whole business. */
export interface InvitationDetails {
  readonly tenantId: string;
  readonly businessName: string;
  readonly roleKey: string;
  readonly invitedBy: string | null;
  readonly locations: readonly string[];
  readonly alreadyAccepted: boolean;
}

/** An invitation of the signed-in person. No `locations` = the whole business. */
export interface MyInvitation {
  readonly id: string;
  readonly businessName: string;
  readonly roleKey: string;
  readonly invitedBy: string | null;
  readonly locations: readonly string[];
}

/** Refusals the API names with a `code`, by the name used in the UI texts. */
const CODES = {
  owner_only: 'owner-only',
  outside_your_rights: 'outside-rights',
  already_member: 'already-member',
  already_invited: 'already-invited',
  invitation_limit: 'limit',
  invitation_too_soon: 'too-soon',
  last_owner: 'last-owner',
  invitation_other_person: 'other-person',
  invitation_expired: 'expired',
  invitation_not_valid: 'not-valid',
  business_unavailable: 'business-unavailable',
} as const;

export type StaffRefusal =
  (typeof CODES)[keyof typeof CODES] | 'invalid-email' | 'forbidden' | 'not-found' | 'failed';
export type StaffResult<T> =
  { readonly kind: 'done'; readonly value: T } | { readonly kind: StaffRefusal };

const MEMBERS = '/api/members';
const INVITATIONS = '/api/invitations';
const MINE = '/api/me/invitations';

/** Staff of the selected business and invitations by email (D8-8). The API decides who may do what. */
@Injectable({ providedIn: 'root' })
export class StaffApi {
  private readonly http = inject(HttpClient);

  members(): Promise<StaffResult<readonly Member[]>> {
    return run(this.http.get<Member[]>(MEMBERS));
  }

  /** Invitations without an answer, newest first. */
  invitations(): Promise<StaffResult<readonly Invitation[]>> {
    return run(this.http.get<Invitation[]>(INVITATIONS));
  }

  invite(request: InviteRequest): Promise<StaffResult<Invitation>> {
    return run(this.http.post<Invitation>(INVITATIONS, request));
  }

  /** Sends a new link; the old one stops working. */
  resend(id: string): Promise<StaffResult<Invitation>> {
    return run(this.http.post<Invitation>(`${INVITATIONS}/${id}/resend`, null));
  }

  cancel(id: string): Promise<StaffResult<unknown>> {
    return run(this.http.delete(`${INVITATIONS}/${id}`));
  }

  /** Replaces every role the person has. A new owner also gets every location. */
  changeRole(membershipId: string, role: RoleKey): Promise<StaffResult<unknown>> {
    return run(this.http.put(`${MEMBERS}/${membershipId}/roles`, { roleKeys: [role] }));
  }

  removeAccess(membershipId: string): Promise<StaffResult<unknown>> {
    return run(this.http.delete(`${MEMBERS}/${membershipId}`));
  }

  /** The invitation of a link, for the person it was sent to. The secret code goes in the body, never in an address. */
  view(token: string): Promise<StaffResult<InvitationDetails>> {
    return this.answer('view', token);
  }

  accept(token: string): Promise<StaffResult<InvitationDetails>> {
    return this.answer('accept', token);
  }

  /** Invitations to the signed-in person's own confirmed email address. */
  mine(): Promise<StaffResult<readonly MyInvitation[]>> {
    return run(this.http.get<MyInvitation[]>(MINE, { context: withoutBusiness() }));
  }

  acceptMine(id: string): Promise<StaffResult<InvitationDetails>> {
    return run(
      this.http.post<InvitationDetails>(`${MINE}/${id}/accept`, null, {
        context: withoutBusiness(),
      }),
    );
  }

  private answer(
    action: 'view' | 'accept',
    token: string,
  ): Promise<StaffResult<InvitationDetails>> {
    return run(
      this.http.post<InvitationDetails>(
        `${INVITATIONS}/${action}`,
        { token },
        { context: withoutBusiness() },
      ),
    );
  }
}

async function run<T>(request: Observable<T>): Promise<StaffResult<T>> {
  try {
    return { kind: 'done', value: await firstValueFrom(request) };
  } catch (error) {
    return { kind: refusalOf(error) };
  }
}

function refusalOf(error: unknown): StaffRefusal {
  if (!(error instanceof HttpErrorResponse)) {
    return 'failed';
  }
  const code: unknown = error.error?.code;
  if (typeof code === 'string' && Object.hasOwn(CODES, code)) {
    return CODES[code as keyof typeof CODES];
  }
  if (error.status === 400 && error.error?.errors?.email) {
    return 'invalid-email';
  }
  return error.status === 403 ? 'forbidden' : error.status === 404 ? 'not-found' : 'failed';
}
