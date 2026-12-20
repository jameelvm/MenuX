import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { Session } from './session';

interface Member {
  readonly userId: string;
  readonly displayName: string;
}

/** Names of the people in the current business. */
@Injectable({ providedIn: 'root' })
export class MembersApi {
  private readonly http = inject(HttpClient);
  private readonly session = inject(Session);

  /**
   * The person's name, or null when it isn't known here: someone who left the business, or the signed-in
   * person may not read the member list (`member.manage`; the API decides).
   */
  async nameOf(userId: string): Promise<string | null> {
    return (await this.namesOf([userId])).get(userId) ?? null;
  }

  /** The known names among these people, with at most one request. */
  async namesOf(userIds: readonly string[]): Promise<ReadonlyMap<string, string>> {
    const names = new Map<string, string>();
    const me = this.session.me();
    if (me && userIds.includes(me.id)) {
      names.set(me.id, me.displayName);
    }
    if (userIds.some((id) => !names.has(id))) {
      try {
        for (const m of await firstValueFrom(this.http.get<Member[]>('/api/members'))) {
          if (userIds.includes(m.userId) && !names.has(m.userId)) {
            names.set(m.userId, m.displayName);
          }
        }
      } catch {
        // The names stay unknown.
      }
    }
    return names;
  }
}
