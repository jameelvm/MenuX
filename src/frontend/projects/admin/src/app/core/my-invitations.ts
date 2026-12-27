import { Injectable, inject, signal } from '@angular/core';
import { InvitationDetails, MyInvitation, StaffApi, StaffResult } from './staff';

/** Invitations waiting for the signed-in person's own answer, found by their confirmed email address. */
@Injectable({ providedIn: 'root' })
export class MyInvitations {
  private readonly api = inject(StaffApi);

  readonly list = signal<readonly MyInvitation[]>([]);

  /** If this fails nothing is shown: the link in the email still works. */
  async load(): Promise<void> {
    const result = await this.api.mine();
    this.list.set(result.kind === 'done' ? result.value : []);
  }

  accept(id: string): Promise<StaffResult<InvitationDetails>> {
    return this.api.acceptMine(id);
  }
}
