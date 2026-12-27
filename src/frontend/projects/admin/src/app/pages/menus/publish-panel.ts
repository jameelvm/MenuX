import {
  Component,
  DestroyRef,
  ElementRef,
  OnInit,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { BusinessStore } from '../../core/business';
import { I18n, TranslatePipe } from '../../core/i18n';
import { pickText } from '../../core/localized';
import { MembersApi } from '../../core/members';
import { MenuDraft, MenusApi } from '../../core/menus';
import {
  Publication,
  PublishJob,
  PublishJobType,
  PublishProblem,
  PublishRefusal,
  PublishRequestResult,
  PublishingApi,
} from '../../core/publishing';
import { ConfirmDialog } from '../../shared/confirm-dialog';
import {
  PUBLISH_STEPS,
  PublishStep,
  SLOW_AFTER,
  StepState,
  distinctProblems,
  isFinished,
  pollDelay,
  problemKey,
  publishState,
  stateKey,
  stepKey,
  stepStates,
} from './publish-state';
import { formatDateTime, isolate, locationList } from './publish-text';
import { RestoreRequest } from './version-history';

type Notice = PublishRefusal | 'unknown' | 'in-progress';

/** Message per refusal; every one says that nothing was changed, or what to do next. */
export const NOTICE_KEYS: Readonly<Record<Notice, string>> = {
  conflict: 'publish.notice.conflict',
  forbidden: 'publish.notice.forbidden',
  'not-active': 'publish.notice.notActive',
  'not-found': 'menu.notFound',
  rejected: 'publish.notice.rejected',
  'key-reused': 'publish.notice.busy',
  busy: 'publish.notice.busy',
  unknown: 'publish.notice.unknown',
  'in-progress': 'publish.notice.inProgress',
  'publication-changed': 'publish.notice.publicationChanged',
  'not-live': 'publish.notice.notLive',
  'already-live': 'publish.notice.alreadyLive',
  'being-archived': 'publish.notice.beingArchived',
  'version-not-found': 'publish.notice.versionNotFound',
};

/** Other words for a restore or for taking the menu offline. */
export const CHANGE_NOTICE_KEYS: Readonly<Partial<Record<Notice, string>>> = {
  forbidden: 'publish.notice.forbiddenChange',
  unknown: 'publish.notice.unknownChange',
  'in-progress': 'publish.notice.inProgressChange',
};

/**
 * Publishing panel of the menu editor (slices 5f, 6b): what is live now, whether newer changes are waiting,
 * and the progress and result of a publish, a restore or taking the menu offline. It only reports what the API says: the job is polled, COMMITTED and
 * LIVE stay separate (D5-19), and the API decides permissions and location scope.
 */
@Component({
  selector: 'adm-publish-panel',
  imports: [ConfirmDialog, RouterLink, TranslatePipe],
  templateUrl: './publish-panel.html',
})
export class PublishPanel implements OnInit {
  readonly menu = input.required<MenuDraft>();
  /** False for someone whose role or locations don't include publishing this menu: they only see its state. */
  readonly allowed = input(true);
  /** A draft change is being saved; its result decides which version can be published. */
  readonly saving = input(false);
  /** Edits on this page that aren't saved yet: they aren't in the draft, so they wouldn't be published. */
  readonly unsavedEdits = input(false);
  readonly itemName = input.required<(itemId: string) => string>();
  readonly locationName = input.required<(locationId: string) => string>();

  /** The menu's locations without a tax setting: named before publishing, never a reason to refuse (D7-9). */
  readonly untaxedLocations = input<readonly string[]>([]);

  /** The draft as the API has it after a publish; the editor takes over its "unpublished changes" flag. */
  readonly draftRead = output<MenuDraft>();
  readonly reloadRequested = output<void>();
  readonly locationsRequested = output<void>();
  /** A publish, restore or take-offline was sent: the editor's earlier message no longer applies. */
  readonly requestSent = output<void>();

  private readonly api = inject(PublishingApi);
  private readonly menus = inject(MenusApi);
  private readonly members = inject(MembersApi);
  private readonly businesses = inject(BusinessStore);
  private readonly i18n = inject(I18n);
  private readonly element = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly offlineDialog = viewChild<ConfirmDialog>('offline');
  private readonly taxDialog = viewChild<ConfirmDialog>('tax');

  protected readonly steps = PUBLISH_STEPS;
  /** Also read by the version history. */
  readonly publication = signal<Publication | null>(null);
  protected readonly loadFailed = signal(false);
  protected readonly job = signal<PublishJob | null>(null);
  protected readonly requesting = signal(false);
  protected readonly settling = signal(false);
  protected readonly checks = signal(0);
  protected readonly noConnection = signal(false);
  protected readonly notice = signal<Notice | null>(null);
  /** What was last asked for here; a followed job says it itself. */
  private readonly requested = signal<PublishJobType>('PUBLISH');
  protected readonly type = computed(() => this.job()?.type ?? this.requested());

  /** A request without a usable answer: repeating its key can't start a second job (D5-11). */
  private unanswered: { readonly request: string; readonly key: string } | null = null;
  /** The publication on screen when the person chose to take the menu offline (D6-1). */
  private seenRevision = 0;
  /** Number of the newest `follow` call; older ones stop. Raised once more when the panel goes away. */
  private run = 0;
  private timer: ReturnType<typeof setTimeout> | undefined;

  protected readonly archived = computed(() => this.menu().status === 'archived');
  readonly suspended = computed(() => (this.businesses.current()?.status ?? 'active') !== 'active');
  protected readonly state = computed(() => {
    const publication = this.publication();
    const menu = this.menu();
    return publication
      ? publishState({
          publication,
          job: this.job(),
          draftVersion: menu.draftVersion,
          hasUnpublishedChanges: menu.hasUnpublishedChanges,
          settling: this.settling(),
        })
      : null;
  });
  protected readonly inProgress = computed(
    () => this.state() === 'publishing' || this.state() === 'committed',
  );
  protected readonly track = computed(() =>
    this.inProgress() || this.state() === 'live' ? stepStates(this.job()?.status) : null,
  );
  protected readonly slow = computed(() => this.inProgress() && this.checks() >= SLOW_AFTER);
  protected readonly problems = computed(() => distinctProblems(this.job()?.errors ?? []));
  /** Once committed the menu's lock is free, so a stuck last step doesn't block the next publish. */
  readonly working = computed(
    () =>
      this.requesting() ||
      this.state() === 'publishing' ||
      (this.state() === 'committed' && !this.slow()),
  );
  /** With something to publish it is the page's main action; otherwise it stays available, but quiet. */
  protected readonly primary = computed(
    () => !['live', 'restored', 'unchanged'].includes(this.state() ?? ''),
  );
  protected readonly publishing = computed(() => this.working() && this.type() === 'PUBLISH');
  protected readonly goingOffline = computed(() => this.working() && this.type() === 'UNPUBLISH');
  protected readonly canTakeOffline = computed(
    () => this.publication()?.status === 'LIVE' && this.state() !== 'offline',
  );
  protected readonly liveLocations = computed(() =>
    locationList(this.publication()?.locationIds ?? [], this.locationName(), 5, this.i18n),
  );
  protected readonly untaxedNames = computed(() =>
    locationList(this.untaxedLocations(), this.locationName(), 5, this.i18n),
  );
  protected readonly detail = computed(() => this.detailText());
  protected readonly publishedAt = computed(() => {
    const publication = this.publication();
    if (publication?.status !== 'LIVE' || !publication.publishedAt) {
      return null;
    }
    const date = formatDateTime(publication.publishedAt, this.i18n.lang());
    const name = this.publisher();
    return name
      ? this.i18n.t('publish.publishedAtBy', { date, name: isolate(name) })
      : this.i18n.t('publish.publishedAt', { date });
  });
  private readonly publishedBy = computed(() => this.publication()?.publishedBy ?? null);
  /** Name of the person who published the live version, when the signed-in person may see it. */
  private readonly publisher = signal<string | null>(null);

  constructor() {
    effect(() => {
      const userId = this.publishedBy();
      this.publisher.set(null);
      if (userId) {
        void this.members.nameOf(userId).then((name) => {
          if (userId === this.publishedBy()) {
            this.publisher.set(name);
          }
        });
      }
    });
    inject(DestroyRef).onDestroy(() => {
      this.run++;
      clearTimeout(this.timer);
    });
  }

  async ngOnInit(): Promise<void> {
    await this.load();
  }

  protected async load(): Promise<void> {
    const run = this.run;
    this.loadFailed.set(false);
    try {
      const publication = await this.api.publication(this.menu().id);
      if (run !== this.run) {
        return;
      }
      this.publication.set(publication);
      if (publication.activeJobId) {
        void this.follow(publication.activeJobId); // started earlier, or by someone else
      } else if (
        publication.status === 'LIVE' &&
        publication.sourceDraftVersion === this.menu().draftVersion &&
        !publication.rolledBackTo // a restore leaves the flag set
      ) {
        void this.catchUp(false, this.menu().draftVersion, run); // the page may have opened right after a publish
      } else if (publication.status === 'LIVE' && publication.rolledBackTo) {
        void this.catchUp(true, null, run); // or right after someone restored a version
      }
    } catch {
      this.loadFailed.set(true);
    }
  }

  protected async publish(): Promise<void> {
    if (this.working() || this.saving() || this.suspended()) {
      return;
    }
    if (this.untaxedLocations().length > 0) {
      this.taxDialog()?.open();
      return;
    }
    await this.send();
  }

  protected async send(): Promise<void> {
    const { id, draftVersion } = this.menu();
    await this.request('PUBLISH', `${draftVersion}`, (key) =>
      this.api.publish(id, draftVersion, key),
    );
  }

  protected askTakeOffline(): void {
    this.seenRevision = this.publication()?.pointerRevision ?? 0;
    this.offlineDialog()?.open();
  }

  protected async takeOffline(): Promise<void> {
    const revision = this.seenRevision;
    await this.request('UNPUBLISH', `${revision}`, (key) =>
      this.api.unpublish(this.menu().id, revision, key),
    );
  }

  /** A restore confirmed in the version history. */
  async restore({ publishNumber, pointerRevision }: RestoreRequest): Promise<void> {
    this.element.nativeElement.scrollIntoView?.({ block: 'nearest' }); // the progress shows here
    await this.request('ROLLBACK', `${publishNumber}|${pointerRevision}`, (key) =>
      this.api.rollback(this.menu().id, publishNumber, pointerRevision, key),
    );
  }

  private async request(
    type: PublishJobType,
    values: string,
    send: (key: string) => Promise<PublishRequestResult>,
  ): Promise<void> {
    if (this.working() || this.suspended()) {
      return;
    }
    const request = `${type}|${values}`;
    const key = this.unanswered?.request === request ? this.unanswered.key : crypto.randomUUID();
    const run = ++this.run; // the previous job is no longer followed
    clearTimeout(this.timer);
    this.job.set(null); // its result would contradict the answer to this request
    this.settling.set(false);
    this.notice.set(null);
    this.requested.set(type);
    this.requesting.set(true);
    this.requestSent.emit();
    const result = await send(key);
    this.requesting.set(false);
    this.unanswered = result.kind === 'unknown' ? { request, key } : null;
    if (run !== this.run) {
      return;
    }
    switch (result.kind) {
      case 'started':
        void this.follow(result.job.jobId, result.job);
        break;
      case 'in-progress':
        this.notice.set('in-progress');
        void this.follow(result.activeJobId);
        break;
      default:
        this.notice.set(result.kind);
    }
  }

  /** A changed draft is reloaded by the editor; a changed publication only here, so edits on the page stay. */
  protected async reload(notice: Notice): Promise<void> {
    this.notice.set(null);
    if (notice === 'conflict') {
      this.reloadRequested.emit();
      return;
    }
    await this.load();
    const draft = await this.menus.get(this.menu().id).catch(() => null);
    if (draft) {
      this.draftRead.emit(draft);
    }
  }

  protected noticeKey(notice: Notice): string {
    const change = this.requested() === 'PUBLISH' ? undefined : CHANGE_NOTICE_KEYS[notice];
    return change ?? NOTICE_KEYS[notice];
  }

  protected stateKey(): string {
    return stateKey(this.state()!, this.type());
  }

  protected stepKey(step: PublishStep): string {
    return stepKey(step, this.type());
  }

  protected stepState(index: number): StepState {
    return this.track()?.[index] ?? 'waiting';
  }

  protected problemKey(problem: PublishProblem): string {
    return problemKey(problem.code, this.type());
  }

  /** A restored version names its items itself: they may be renamed or gone in the catalog. */
  protected problemItem(problem: PublishProblem): string | null {
    const language = this.businesses.current()?.defaultLanguage ?? '';
    return (
      pickText(problem.itemName, this.i18n.lang(), language) ||
      (problem.itemId ? this.itemName()(problem.itemId) : null)
    );
  }

  /**
   * An item that no longer exists can't be opened, and changing an item can't repair an old version. Every
   * other item problem is fixed on the item's page.
   */
  protected canOpen(problem: PublishProblem): boolean {
    return this.type() === 'PUBLISH' && problem.itemId !== null && problem.code !== 'item_missing';
  }

  // ------------------------------------------------------------------ following a job

  /** Reads the job until it ends. Failed reads are repeated: the publish itself goes on without us. */
  private async follow(jobId: string, first: PublishJob | null = null): Promise<void> {
    const { id } = this.menu();
    const run = ++this.run;
    clearTimeout(this.timer);
    this.job.set(first);
    this.checks.set(0);
    this.noConnection.set(false);
    this.settling.set(false);

    let job = first;
    let failures = 0;
    while (!job || !isFinished(job.status)) {
      if (job || failures > 0) {
        await this.pause(pollDelay(this.checks()));
      }
      const before = job?.status;
      try {
        job = await this.api.job(id, jobId);
        failures = 0;
      } catch {
        failures++;
      }
      if (run !== this.run) {
        return;
      }
      this.noConnection.set(failures >= 3);
      this.checks.update((n) => n + 1);
      if (job && failures === 0) {
        if (job.status === 'COMMITTED' && before !== 'COMMITTED') {
          await this.refreshPublication(run); // the new version number
        }
        if (isFinished(job.status)) {
          break;
        }
        this.job.set(job);
      }
    }
    await this.settle(job, run);
  }

  /** After the job: what is published now, and whether newer changes are waiting. */
  private async settle(job: PublishJob, run: number): Promise<void> {
    const published = job.status === 'LIVE' || job.status === 'UNCHANGED';
    await this.refreshPublication(run);
    if (run !== this.run) {
      return;
    }
    this.settling.set(published);
    this.job.set(job);
    this.notice.set(null);
    if (published) {
      // Only a publish clears the menu's flag; a restore or going offline sets it (D5-15).
      await this.catchUp(job.type !== 'PUBLISH', job.draftVersion, run);
    }
    if (run === this.run) {
      this.settling.set(false);
    }
  }

  /**
   * A separate event updates the menu's "unpublished changes" flag shortly after the commit, so an old flag is
   * read again a few times. If it stays set after a publish, there really are newer changes (for example in
   * the catalog).
   */
  private async catchUp(
    wanted: boolean,
    publishedDraft: number | null,
    run: number,
  ): Promise<void> {
    const { id } = this.menu();
    for (let attempt = 0; attempt < 6 && this.menu().hasUnpublishedChanges !== wanted; attempt++) {
      if (attempt > 0) {
        await this.pause(1500);
      }
      const draft = run === this.run ? await this.menus.get(id).catch(() => null) : null;
      if (run !== this.run) {
        return;
      }
      if (draft) {
        this.draftRead.emit(draft);
        if (publishedDraft !== null && draft.draftVersion !== publishedDraft) {
          return; // edited since
        }
      }
    }
  }

  private async refreshPublication(run: number): Promise<void> {
    const publication = await this.api.publication(this.menu().id).catch(() => null);
    if (publication && run === this.run) {
      this.publication.set(publication);
    }
  }

  private pause(ms: number): Promise<void> {
    return new Promise((resolve) => {
      this.timer = setTimeout(resolve, ms);
    });
  }

  // ------------------------------------------------------------------ texts

  private detailText(): string {
    const publication = this.publication();
    const number = String(publication?.publishNumber ?? '');
    const isLive = publication?.status === 'LIVE';
    const count = publication?.locationIds.length ?? 0;
    const state = this.state();
    const type = this.type();
    const change = type === 'PUBLISH' ? null : type.toLowerCase();
    switch (state) {
      case null:
        return '';
      case 'publishing':
        return this.i18n.t(
          this.job()?.status !== 'BUILDING'
            ? 'publish.detail.queued'
            : change
              ? `publish.detail.${change}.building`
              : 'publish.detail.building',
        );
      case 'live':
        return this.i18n.t(
          count === 0
            ? 'publish.detail.liveNowhere'
            : count === 1
              ? 'publish.detail.liveOne'
              : 'publish.detail.live',
          { number, count: String(count) },
        );
      case 'failed':
        return this.i18n.t(
          isLive
            ? 'publish.detail.failedLive'
            : change
              ? 'publish.detail.failedOffline'
              : 'publish.detail.failedFirst',
          { number },
        );
      case 'committed':
        return this.i18n.t(
          change ? `publish.detail.${change}.committed` : 'publish.detail.committed',
          { number },
        );
      case 'restored':
        // The restored version may have been made from this very draft; then nothing in it is waiting.
        return this.i18n.t(
          publication?.sourceDraftVersion === this.menu().draftVersion
            ? 'publish.detail.restoredSameDraft'
            : 'publish.detail.restored',
          { number, from: String(publication?.rolledBackTo ?? '') },
        );
      default:
        return this.i18n.t(`publish.detail.${state}`, { number });
    }
  }
}
