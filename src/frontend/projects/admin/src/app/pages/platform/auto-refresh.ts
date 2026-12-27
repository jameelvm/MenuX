import { DestroyRef, inject, signal } from '@angular/core';
import { PlatformRefusal, PlatformResult } from '../../core/platform';

export const REFRESH_MS = 15_000;

/**
 * Loads a page at once and then again every 15 seconds while its browser tab is visible (D8-7). After a failed refresh the last
 * answer stays on screen with a message. The API records the opening of a page, not these refreshes. Create it in an
 * injection context.
 */
export class AutoRefresh<T> {
  readonly data = signal<T | null>(null);
  readonly readAt = signal<Date | null>(null);
  readonly problem = signal<PlatformRefusal | null>(null);

  private timer: ReturnType<typeof setTimeout> | undefined;
  private opened = false;
  private destroyed = false;
  private latest = 0;

  constructor(private readonly read: (refresh: boolean) => Promise<PlatformResult<T>>) {
    const visible = () => {
      if (document.visibilityState === 'visible') {
        void this.load();
      } else {
        clearTimeout(this.timer);
      }
    };
    document.addEventListener('visibilitychange', visible);
    inject(DestroyRef).onDestroy(() => {
      this.destroyed = true;
      clearTimeout(this.timer);
      document.removeEventListener('visibilitychange', visible);
    });
    queueMicrotask(() => void this.load()); // after the component has its inputs
  }

  async load(): Promise<void> {
    clearTimeout(this.timer);
    if (this.destroyed) {
      return;
    }
    const turn = ++this.latest;
    const result = await this.read(this.opened);
    if (this.destroyed || turn !== this.latest) {
      return;
    }
    if (result.kind === 'done') {
      this.opened = true;
      this.data.set(result.value);
      this.readAt.set(new Date());
      this.problem.set(null);
    } else {
      this.problem.set(result.kind);
      if (result.kind === 'gone') {
        this.data.set(null); // the deletion was cancelled, or this person is no longer a Super Admin
        return;
      }
    }
    if (document.visibilityState === 'visible') {
      this.timer = setTimeout(() => void this.load(), REFRESH_MS);
    }
  }
}
