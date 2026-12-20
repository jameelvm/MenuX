import {
  Component,
  DestroyRef,
  OnInit,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { BusinessStore } from '../../core/business';
import { I18n, TranslatePipe } from '../../core/i18n';
import { MembersApi } from '../../core/members';
import { MenuDraft, MenusApi } from '../../core/menus';
import {
  Publication,
  PublishJob,
  PublishProblem,
  PublishRefusal,
  PublishingApi,
} from '../../core/publishing';
import {
  PUBLISH_STEPS,
  SLOW_AFTER,
  StepState,
  distinctProblems,
  isFinished,
  pollDelay,
  problemKey,
  publishState,
  stepStates,
} from './publish-state';

type Notice = PublishRefusal | 'unknown' | 'in-progress';

/** Message per refusal; every one says whether something was published and what to do. */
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
};

/**
 * Publishing panel of the menu editor (slice 5f): what is live now, whether newer changes are waiting, and
 * the progress and result of a publish. It only reports what the API says: the job is polled, COMMITTED and
 * LIVE stay separate (D5-19), and the API decides permissions and location scope.
 */
@Component({
  selector: 'adm-publish-panel',
  imports: [RouterLink, TranslatePipe],
  templateUrl: './publish-panel.html',
})
export class PublishPanel implements OnInit {
  readonly menu = input.required<MenuDraft>();
  /** A draft change is being saved; its result decides which version can be published. */
  readonly saving = input(false);
  /** Edits on this page that aren't saved yet: they aren't in the draft, so they wouldn't be published. */
  readonly unsavedEdits = input(false);
  readonly itemName = input.required<(itemId: string) => string>();

  /** The draft as the API has it after a publish; the editor takes over its "unpublished changes" flag. */
  readonly draftRead = output<MenuDraft>();
  readonly reloadRequested = output<void>();
  readonly locationsRequested = output<void>();

  private readonly api = inject(PublishingApi);
  private readonly menus = inject(MenusApi);
  private readonly members = inject(MembersApi);
  private readonly businesses = inject(BusinessStore);
  private readonly i18n = inject(I18n);

  protected readonly steps = PUBLISH_STEPS;
  protected readonly publication = signal<Publication | null>(null);
  protected readonly loadFailed = signal(false);
  protected readonly job = signal<PublishJob | null>(null);
  protected readonly requesting = signal(false);
  protected readonly settling = signal(false);
  protected readonly checks = signal(0);
  protected readonly noConnection = signal(false);
  protected readonly notice = signal<Notice | null>(null);

  /** A request without a usable answer: repeating its key can't start a second publish (D5-11). */
  private unanswered: { readonly draftVersion: number; readonly key: string } | null = null;
  /** Number of the newest `follow` call; older ones stop. Raised once more when the panel goes away. */
  private run = 0;
  private timer: ReturnType<typeof setTimeout> | undefined;

  protected readonly archived = computed(() => this.menu().status === 'archived');
  protected readonly suspended = computed(
    () => (this.businesses.current()?.status ?? 'active') !== 'active',
  );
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
  protected readonly working = computed(
    () =>
      this.requesting() ||
      this.state() === 'publishing' ||
      (this.state() === 'committed' && !this.slow()),
  );
  /** With something to publish it is the page's main action; otherwise it stays available, but quiet. */
  protected readonly primary = computed(
    () => this.state() !== 'live' && this.state() !== 'unchanged',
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
      ? this.i18n.t('publish.publishedAtBy', { date, name: `\u2068${name}\u2069` })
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
        publication.sourceDraftVersion === this.menu().draftVersion
      ) {
        void this.catchUp(this.menu().draftVersion, run); // the page may have opened right after a publish
      }
    } catch {
      this.loadFailed.set(true);
    }
  }

  protected async publish(): Promise<void> {
    if (this.working() || this.saving() || this.suspended()) {
      return;
    }
    const { id, draftVersion } = this.menu();
    const key =
      this.unanswered?.draftVersion === draftVersion ? this.unanswered.key : crypto.randomUUID();
    const run = ++this.run; // the previous publish is no longer followed
    clearTimeout(this.timer);
    this.job.set(null); // its result would contradict the answer to this request
    this.settling.set(false);
    this.notice.set(null);
    this.requesting.set(true);
    const result = await this.api.publish(id, draftVersion, key);
    this.requesting.set(false);
    this.unanswered = result.kind === 'unknown' ? { draftVersion, key } : null;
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

  protected reload(): void {
    this.notice.set(null);
    this.reloadRequested.emit();
  }

  protected noticeKey(notice: Notice): string {
    return NOTICE_KEYS[notice];
  }

  protected stepState(index: number): StepState {
    return this.track()?.[index] ?? 'waiting';
  }

  protected problemKey(problem: PublishProblem): string {
    return problemKey(problem.code);
  }

  /** An item that no longer exists can't be opened; every other item problem is fixed on the item's page. */
  protected canOpen(problem: PublishProblem): boolean {
    return problem.itemId !== null && problem.code !== 'item_missing';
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
      await this.catchUp(job.draftVersion, run);
    }
    if (run === this.run) {
      this.settling.set(false);
    }
  }

  /**
   * A separate event clears the menu's "unpublished changes" flag shortly after the commit, so a flag that is
   * still set is read again a few times. If it stays set, there really are newer changes (for example in the
   * catalog).
   */
  private async catchUp(publishedDraft: number | null, run: number): Promise<void> {
    const { id } = this.menu();
    for (let attempt = 0; attempt < 6 && this.menu().hasUnpublishedChanges; attempt++) {
      if (attempt > 0) {
        await this.pause(1500);
      }
      const draft = run === this.run ? await this.menus.get(id).catch(() => null) : null;
      if (run !== this.run) {
        return;
      }
      if (draft) {
        this.draftRead.emit(draft);
        if (draft.draftVersion !== publishedDraft) {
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
    switch (state) {
      case null:
        return '';
      case 'publishing':
        return this.i18n.t(
          this.job()?.status === 'BUILDING' ? 'publish.detail.building' : 'publish.detail.queued',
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
        return this.i18n.t(isLive ? 'publish.detail.failedLive' : 'publish.detail.failedFirst', {
          number,
        });
      default:
        return this.i18n.t(`publish.detail.${state}`, { number });
    }
  }
}

function formatDateTime(iso: string, lang: string): string {
  return new Intl.DateTimeFormat(lang, { dateStyle: 'medium', timeStyle: 'short' }).format(
    new Date(iso),
  );
}
