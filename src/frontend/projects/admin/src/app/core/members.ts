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
    const me = this.session.me();
    if (me?.id === userId) {
      return me.displayName;
    }
    try {
      const members = await firstValueFrom(this.http.get<Member[]>('/api/members'));
      return members.find((m) => m.userId === userId)?.displayName ?? null;
    } catch {
      return null;
    }
  }
}
