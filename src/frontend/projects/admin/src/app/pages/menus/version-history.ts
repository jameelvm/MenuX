import {
  Component,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { I18n, TranslatePipe } from '../../core/i18n';
import { MembersApi } from '../../core/members';
import { Publication, PublishedVersion, PublishingApi } from '../../core/publishing';
import { ConfirmDialog } from '../../shared/confirm-dialog';
import { formatDateTime, isolate, locationList } from './publish-text';

/** A confirmed restore: the version, and the publication the person saw when they decided (D6-1). */
export interface RestoreRequest {
  readonly publishNumber: number;
  readonly pointerRevision: number;
}

/**
 * Version history of a menu (slice 6b): every published version, newest first, and "Restore this version"
 * with the warning about old prices and allergens (D6-5). The publishing panel runs and follows the restore.
 */
@Component({
  selector: 'adm-version-history',
  imports: [ConfirmDialog, TranslatePipe],
  templateUrl: './version-history.html',
})
export class VersionHistory {
  readonly menuId = input.required<string>();
  readonly publication = input.required<Publication | null>();
  /** Another publishing job is running, or the business isn't active. */
  readonly disabled = input(false);
  /** An archived menu can't go live, so its history is only shown. */
  readonly readOnly = input(false);
  readonly locationName = input.required<(id: string) => string>();
  readonly restore = output<RestoreRequest>();

  private readonly api = inject(PublishingApi);
  private readonly members = inject(MembersApi);
  private readonly i18n = inject(I18n);
  private readonly dialog = viewChild.required(ConfirmDialog);

  protected readonly versions = signal<readonly PublishedVersion[] | null>(null);
  protected readonly nextCursor = signal<string | null>(null);
  protected readonly loading = signal(false);
  /** The read that failed, so "Try again" repeats exactly that one. */
  protected readonly failed = signal<{ readonly cursor: string | null } | null>(null);
  protected readonly target = signal<PublishedVersion | null>(null);
  private readonly names = signal<ReadonlyMap<string, string>>(new Map());
  private seenRevision = 0;
  /** Number of the newest read; answers of older ones are ignored. */
  private run = 0;

  protected readonly liveNumber = computed(() => {
    const publication = this.publication();
    return publication?.status === 'LIVE' ? publication.publishNumber : null;
  });
  private readonly revision = computed(() => this.publication()?.pointerRevision ?? null);

  constructor() {
    effect(() => {
      this.menuId();
      this.revision(); // something was published, restored or taken offline: there may be a new version
      untracked(() => void this.load(null));
    });
  }

  protected async load(cursor: string | null): Promise<void> {
    const run = ++this.run;
    this.loading.set(true);
    this.failed.set(null);
    try {
      const page = await this.api.versions(this.menuId(), cursor);
      if (run !== this.run) {
        return;
      }
      this.versions.update((shown) =>
        cursor && shown ? [...shown, ...page.versions] : page.versions,
      );
      this.nextCursor.set(page.nextCursor);
      void this.loadNames(page.versions);
    } catch {
      if (run === this.run) {
        this.failed.set({ cursor });
      }
    } finally {
      if (run === this.run) {
        this.loading.set(false);
      }
    }
  }

  protected ask(version: PublishedVersion): void {
    this.target.set(version);
    this.seenRevision = this.revision() ?? 0;
    this.dialog().open();
  }

  protected confirm(): void {
    const version = this.target();
    if (version) {
      this.restore.emit({
        publishNumber: version.publishNumber,
        pointerRevision: this.seenRevision,
      });
    }
  }

  protected published(version: PublishedVersion): string {
    const date = formatDateTime(version.publishedAt, this.i18n.lang());
    const name = this.names().get(version.publishedBy);
    return name
      ? this.i18n.t('publish.publishedAtBy', { date, name: isolate(name) })
      : this.i18n.t('publish.publishedAt', { date });
  }

  protected items(version: PublishedVersion): string {
    return version.itemCount === 1
      ? this.i18n.t('menu.itemCountOne')
      : this.i18n.t('menu.itemCount', { count: String(version.itemCount) });
  }

  protected locations(version: PublishedVersion, max: number): string {
    return locationList(version.locationIds, this.locationName(), max, this.i18n);
  }

  private async loadNames(versions: readonly PublishedVersion[]): Promise<void> {
    const unknown = new Set(
      versions.map((v) => v.publishedBy).filter((id) => !this.names().has(id)),
    );
    if (unknown.size > 0) {
      const found = await this.members.namesOf([...unknown]);
      this.names.update((names) => new Map([...names, ...found]));
    }
  }
}
