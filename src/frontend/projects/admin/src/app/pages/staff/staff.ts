import {
  Component,
  ElementRef,
  Injector,
  OnDestroy,
  OnInit,
  afterNextRender,
  computed,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { Router } from '@angular/router';
import { BusinessStore } from '../../core/business';
import { I18n, TranslatePipe } from '../../core/i18n';
import { Location, LocationsApi } from '../../core/locations';
import { Session } from '../../core/session';
import { Invitation, Member, RoleKey, StaffApi, StaffRefusal, isRole } from '../../core/staff';
import { ConfirmDialog } from '../../shared/confirm-dialog';
import { formatDateTime, isolate, locationList } from '../menus/publish-text';
import { ChangeRoleForm } from './change-role-form';
import { InviteForm } from './invite-form';

/** How often the list is read again while an invitation email is on its way. */
export const EMAIL_CHECK_MS = 4000;

/** The people who can work in the business, and invitations that wait for an answer (D8-8). */
@Component({
  selector: 'adm-staff',
  imports: [TranslatePipe, ConfirmDialog, InviteForm, ChangeRoleForm],
  template: `
    <div class="page-header">
      <div class="page-header-text">
        <h1 id="staff-title">{{ title() | t }}</h1>
        @if (!formOpen()) {
          <p class="page-lead">{{ 'staff.lead' | t }}</p>
        }
      </div>
      @if (state() === 'ready' && !formOpen()) {
        <button #inviteButton type="button" class="btn btn-primary" (click)="startInvite()">
          + {{ 'staff.invite' | t }}
        </button>
      }
    </div>

    @if (notice(); as n) {
      <p
        class="notice editor-notice"
        [class.notice-error]="n.error"
        [class.notice-success]="!n.error"
        [attr.role]="n.error ? 'alert' : 'status'"
      >
        {{ n.key | t: n.params }}
      </p>
    }

    @switch (state()) {
      @case ('loading') {
        <p class="muted" role="status">{{ 'common.loading' | t }}</p>
      }
      @case ('forbidden') {
        <p class="notice notice-warning" role="alert">{{ 'staff.notAllowed' | t }}</p>
      }
      @case ('error') {
        <div class="notice notice-error" role="alert">
          <div class="stack-tight">
            <span>{{ 'error.generic' | t }}</span>
            <div>
              <button type="button" class="btn btn-small" (click)="load()">
                {{ 'common.retry' | t }}
              </button>
            </div>
          </div>
        </div>
      }
      @default {
        @if (inviting()) {
          <adm-invite-form
            [locations]="locations()"
            [allLocationsAllowed]="hasAllLocations()"
            [ownerAllowed]="isOwner()"
            (invited)="invited($event)"
            (cancelled)="closeInvite()"
          />
        } @else if (changing(); as member) {
          <adm-change-role-form
            [member]="member"
            [ownerAllowed]="isOwner()"
            [isMe]="isMe(member)"
            (changed)="roleChanged(member, $event)"
            (closed)="closeChange(member)"
          />
        } @else {
          <div class="stack staff-lists">
            @if (invitations().length > 0) {
              <section class="stack-tight" aria-labelledby="waiting-title">
                <h2 id="waiting-title">{{ 'staff.waiting' | t }}</h2>
                <ul class="item-list">
                  @for (invitation of invitations(); track invitation.id) {
                    <li class="location-row">
                      <div class="location-main">
                        <span class="item-text">
                          <span class="item-name"
                            ><bdi>{{ invitation.email }}</bdi></span
                          >
                          <span class="location-meta muted small">
                            <span>{{ roleName(invitation.roleKey) }}</span>
                            <span>{{ where(invitation.locationIds) }}</span>
                            <span>{{
                              (invitation.status === 'expired'
                                ? 'staff.expiredOn'
                                : 'staff.expiresOn'
                              ) | t: { date: date(invitation.expiresAt) }
                            }}</span>
                          </span>
                        </span>
                        <span
                          class="chip"
                          [class.chip-warning]="stateOf(invitation) !== 'sent'"
                          [class.chip-dot]="stateOf(invitation) !== 'sent'"
                          >{{ 'staff.invitation.' + stateOf(invitation) | t }}</span
                        >
                      </div>
                      @if (isOwner() || invitation.roleKey !== 'owner') {
                        <div class="row row-tight location-actions">
                          <button
                            type="button"
                            class="btn btn-small btn-quiet"
                            [disabled]="busy()"
                            (click)="resend(invitation)"
                            [attr.aria-label]="'staff.resendTo' | t: { email: invitation.email }"
                          >
                            {{ 'staff.resend' | t }}
                          </button>
                          <button
                            type="button"
                            class="btn btn-small btn-quiet btn-danger-text"
                            [disabled]="busy()"
                            (click)="cancel(invitation)"
                            [attr.aria-label]="'staff.cancelFor' | t: { email: invitation.email }"
                          >
                            {{ 'staff.cancelInvitation' | t }}
                          </button>
                        </div>
                      }
                    </li>
                  }
                </ul>
              </section>
            }

            <section class="stack-tight" aria-labelledby="members-title">
              <h2 id="members-title">{{ 'staff.members' | t }}</h2>
              <ul class="item-list">
                @for (member of members(); track member.membershipId) {
                  <li class="location-row">
                    <div class="location-main">
                      <span class="item-text">
                        <span class="item-name"
                          ><bdi>{{ member.displayName || member.email }}</bdi>
                          @if (isMe(member)) {
                            <span class="muted"> {{ 'staff.you' | t }}</span>
                          }
                        </span>
                        <span class="location-meta muted small">
                          <bdi>{{ member.email }}</bdi>
                          <span>{{ where(member.locationIds) }}</span>
                        </span>
                      </span>
                      @for (role of member.roles; track role) {
                        <span class="chip">{{ roleName(role) }}</span>
                      }
                    </div>
                    <div class="row row-tight location-actions">
                      @if (isOnlyOwner(member)) {
                        <span class="muted small">{{ 'staff.onlyOwner' | t }}</span>
                      } @else if (isOwner() || !member.roles.includes('owner')) {
                        <button
                          type="button"
                          class="btn btn-small btn-quiet"
                          [id]="'change-' + member.membershipId"
                          [disabled]="busy()"
                          (click)="startChange(member)"
                          [attr.aria-label]="'staff.changeRoleOf' | t: { name: nameOf(member) }"
                        >
                          {{ 'staff.changeRole' | t }}
                        </button>
                        <button
                          type="button"
                          class="btn btn-small btn-quiet btn-danger-text"
                          [disabled]="busy()"
                          (click)="askRemove(member)"
                          [attr.aria-label]="'staff.removeNamed' | t: { name: nameOf(member) }"
                        >
                          {{ 'staff.remove' | t }}
                        </button>
                      }
                    </div>
                  </li>
                }
              </ul>
            </section>
          </div>
        }
      }
    }

    <adm-confirm-dialog
      [title]="'staff.removeTitle' | t: { name: pendingName() }"
      [action]="'staff.remove' | t"
      [danger]="true"
      (confirmed)="remove()"
    >
      <p>{{ (pendingIsMe() ? 'staff.removeSelfText' : 'staff.removeText') | t }}</p>
    </adm-confirm-dialog>
  `,
})
export class Staff implements OnInit, OnDestroy {
  private readonly api = inject(StaffApi);
  private readonly locationsApi = inject(LocationsApi);
  private readonly session = inject(Session);
  private readonly businesses = inject(BusinessStore);
  private readonly router = inject(Router);
  private readonly i18n = inject(I18n);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly inviteButton = viewChild<ElementRef<HTMLButtonElement>>('inviteButton');
  private readonly removing = viewChild.required(ConfirmDialog);

  protected readonly state = signal<'loading' | 'ready' | 'forbidden' | 'error'>('loading');
  protected readonly members = signal<readonly Member[]>([]);
  protected readonly invitations = signal<readonly Invitation[]>([]);
  protected readonly locations = signal<readonly Location[]>([]);
  /** The invite form takes the place of the lists (product owner, 2026-12-26). */
  protected readonly inviting = signal(false);
  /** So does the form for this person's role. */
  protected readonly changing = signal<Member | null>(null);
  protected readonly formOpen = computed(() => this.inviting() || this.changing() !== null);
  protected readonly title = computed(() =>
    this.inviting() ? 'staff.invite' : this.changing() ? 'staff.changeRole' : 'nav.staff',
  );
  protected readonly busy = signal(false);
  protected readonly pending = signal<Member | null>(null);
  protected readonly notice = signal<{
    error: boolean;
    key: string;
    params?: Record<string, string>;
  } | null>(null);

  // What to offer; the API checks every action again.
  private readonly me = computed(() => this.members().find((m) => this.isMe(m)));
  protected readonly isOwner = computed(() => this.me()?.roles.includes('owner') ?? false);
  protected readonly hasAllLocations = computed(() => this.me()?.locationIds.length === 0);
  private readonly owners = computed(() => this.members().filter((m) => m.roles.includes('owner')));

  protected readonly pendingName = computed(() => {
    const member = this.pending();
    return member ? this.nameOf(member) : '';
  });
  protected readonly pendingIsMe = computed(() => {
    const member = this.pending();
    return member !== null && this.isMe(member);
  });

  private timer: ReturnType<typeof setTimeout> | undefined;
  private left = false;

  ngOnInit(): Promise<void> {
    return this.load();
  }

  ngOnDestroy(): void {
    this.left = true;
    clearTimeout(this.timer);
  }

  protected async load(): Promise<void> {
    this.state.set('loading');
    this.state.set(await this.read());
  }

  protected isMe(member: Member): boolean {
    return member.userId === this.session.me()?.id;
  }

  protected isOnlyOwner(member: Member): boolean {
    return this.owners().length === 1 && this.owners()[0] === member;
  }

  protected nameOf(member: Member): string {
    return isolate(member.displayName || member.email);
  }

  protected roleName(key: string): string {
    return isRole(key) ? this.i18n.t(`role.${key}`) : key;
  }

  protected where(ids: readonly string[]): string {
    const nameOf = (id: string) =>
      this.locations().find((l) => l.id === id)?.name ?? this.i18n.t('staff.otherLocation');
    return ids.length === 0
      ? this.i18n.t('staff.allLocations')
      : locationList(ids, nameOf, 3, this.i18n);
  }

  protected stateOf(invitation: Invitation): 'expired' | Invitation['emailStatus'] {
    return invitation.status === 'expired' ? 'expired' : invitation.emailStatus;
  }

  protected date(iso: string): string {
    return formatDateTime(iso, this.i18n.lang());
  }

  protected startInvite(): void {
    this.notice.set(null);
    this.inviting.set(true);
  }

  protected closeInvite(): void {
    this.inviting.set(false);
    afterNextRender(() => this.inviteButton()?.nativeElement.focus(), { injector: this.injector });
  }

  protected invited(invitation: Invitation): Promise<void> {
    this.closeInvite();
    this.say('staff.invited', { name: isolate(invitation.email) });
    return this.refresh();
  }

  protected startChange(member: Member): void {
    this.notice.set(null);
    this.changing.set(member);
  }

  protected closeChange(member: Member): void {
    this.changing.set(null);
    afterNextRender(
      () =>
        this.host.nativeElement
          .querySelector<HTMLElement>(`#change-${member.membershipId}`)
          ?.focus(),
      { injector: this.injector },
    );
  }

  protected async roleChanged(member: Member, role: RoleKey): Promise<void> {
    this.closeChange(member);
    this.say('staff.roleChanged', { name: this.nameOf(member), role: this.roleName(role) });
    if (this.isMe(member)) {
      await this.businesses.refresh(); // the navigation follows the new role
    }
    await this.refresh();
  }

  protected resend(invitation: Invitation): Promise<void> {
    return this.change(this.api.resend(invitation.id), 'staff.resent', invitation.email);
  }

  protected cancel(invitation: Invitation): Promise<void> {
    return this.change(this.api.cancel(invitation.id), 'staff.cancelled', invitation.email);
  }

  protected askRemove(member: Member): void {
    this.pending.set(member);
    this.removing().open();
  }

  protected async remove(): Promise<void> {
    const member = this.pending();
    if (!member) {
      return;
    }
    if (!this.isMe(member)) {
      await this.change(
        this.api.removeAccess(member.membershipId),
        'staff.removed',
        member.displayName || member.email,
      );
      return;
    }
    this.busy.set(true);
    const result = await this.api.removeAccess(member.membershipId);
    this.busy.set(false);
    if (result.kind !== 'done') {
      this.fail(result.kind);
      return;
    }
    this.businesses.clear();
    this.businesses.businesses.set(null); // read again by the picker, now without this business
    await this.router.navigate(['/businesses']);
  }

  private async change(
    request: Promise<{ readonly kind: 'done' | StaffRefusal }>,
    done: string,
    name: string,
  ): Promise<void> {
    this.busy.set(true);
    this.notice.set(null);
    const result = await request;
    if (result.kind === 'done') {
      this.say(done, { name: isolate(name) });
    } else {
      this.fail(result.kind);
    }
    await this.refresh(); // someone may have accepted, or another manager changed something
    this.busy.set(false);
  }

  private checkEmailLater(): void {
    clearTimeout(this.timer);
    if (!this.left && this.invitations().some((i) => this.stateOf(i) === 'sending')) {
      this.timer = setTimeout(() => void this.refresh(), EMAIL_CHECK_MS);
    }
  }

  private say(key: string, params: Record<string, string>): void {
    this.notice.set({ error: false, key, params });
  }

  private fail(refusal: StaffRefusal): void {
    this.notice.set({ error: true, key: `staff.problem.${refusal}` });
  }

  /** Reads the lists again; if that fails, the ones on screen stay. */
  private async refresh(): Promise<void> {
    const state = await this.read();
    if (state === 'forbidden') {
      this.state.set(state);
    }
  }

  private async read(): Promise<'ready' | 'forbidden' | 'error'> {
    const [members, invitations, locations] = await Promise.all([
      this.api.members(),
      this.api.invitations(),
      this.locationsApi.list().catch(() => null),
    ]);
    if (members.kind === 'forbidden' || invitations.kind === 'forbidden') {
      return 'forbidden';
    }
    if (members.kind !== 'done' || invitations.kind !== 'done' || !locations) {
      return 'error';
    }
    this.members.set(members.value);
    this.invitations.set(invitations.value);
    this.locations.set(locations);
    this.checkEmailLater();
    return 'ready';
  }
}
