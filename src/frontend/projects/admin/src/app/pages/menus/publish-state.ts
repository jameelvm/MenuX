import {
  Publication,
  PublishJob,
  PublishJobStatus,
  PublishJobType,
  PublishProblem,
} from '../../core/publishing';

/** What the publishing panel says. One state at a time, so the person always reads one clear answer. */
export const PUBLISH_STATES = [
  'draft',
  'changes',
  'publishing',
  'committed',
  'live',
  'restored',
  'unchanged',
  'superseded',
  'failed',
  'offline',
] as const;
export type PublishState = (typeof PUBLISH_STATES)[number];

/** The stages a person can follow; they match the job statuses, nothing is estimated. */
export const PUBLISH_STEPS = ['build', 'locations', 'live'] as const;
export type PublishStep = (typeof PUBLISH_STEPS)[number];
export type StepState = 'done' | 'current' | 'waiting';

/** Error codes with their own text; any other code gets a general one. */
export const PUBLISH_ERROR_CODES: readonly string[] = [
  'item_missing',
  'item_archived',
  'price_missing',
  'price_conflict',
  'image_unavailable',
  'too_many_locations',
  'snapshot_too_large',
  'tenant_not_active',
  'tenant_status_unverified',
  'attempts_exhausted',
  'publication_changed',
  'tenant_deleted',
  'version_unavailable',
];

/** States that are worded by what the person asked for; the others read the same after any job. */
export const JOB_STATES = ['publishing', 'committed', 'failed'] as const;

export interface PublishFacts {
  readonly publication: Publication;
  /** The job followed on this page, if any. */
  readonly job: PublishJob | null;
  readonly draftVersion: number;
  readonly hasUnpublishedChanges: boolean;
  /** The job ended, but the menu's "unpublished changes" flag may not have caught up yet. */
  readonly settling: boolean;
}

export function isFinished(status: PublishJobStatus): boolean {
  return status !== 'REQUESTED' && status !== 'BUILDING' && status !== 'COMMITTED';
}

export function publishState(facts: PublishFacts): PublishState {
  const { publication, job } = facts;
  switch (job?.status) {
    case 'REQUESTED':
    case 'BUILDING':
      return 'publishing';
    case 'COMMITTED':
      return 'committed';
    case 'FAILED':
      return 'failed';
    case 'SUPERSEDED':
      return 'superseded';
    case 'LIVE':
    case 'UNCHANGED': {
      // Both leave the draft different from what guests see, whatever the menu's flag says by now.
      if (job.type === 'UNPUBLISH') {
        return 'offline';
      }
      if (job.type === 'ROLLBACK') {
        return 'restored';
      }
      // While settling, only an edit made here counts as newer: the old flag would say "unpublished
      // changes" right after a successful publish.
      const newer = facts.settling
        ? job.draftVersion !== facts.draftVersion
        : facts.hasUnpublishedChanges;
      if (!newer) {
        return job.status === 'LIVE' ? 'live' : 'unchanged';
      }
      break;
    }
  }
  switch (publication.status) {
    case 'NOT_PUBLISHED':
      return 'draft';
    case 'UNPUBLISHED':
      return 'offline';
    default:
      if (!facts.hasUnpublishedChanges) {
        return 'live';
      }
      // After a restore the older version is live on purpose: not a reason to publish the draft.
      return publication.rolledBackTo ? 'restored' : 'changes';
  }
}

/** The track's stages, or null when there is nothing to follow. */
export function stepStates(status: PublishJobStatus | undefined): readonly StepState[] | null {
  switch (status) {
    case 'REQUESTED':
    case 'BUILDING':
      return ['current', 'waiting', 'waiting'];
    case 'COMMITTED':
      return ['done', 'current', 'waiting'];
    case 'LIVE':
      return ['done', 'done', 'done'];
    default:
      return null;
  }
}

/** An item placed in two sections is reported twice; the person fixes it once. */
export function distinctProblems(problems: readonly PublishProblem[]): readonly PublishProblem[] {
  const byKey = new Map(
    problems.map((p) => [`${p.code}|${p.itemId ?? ''}|${p.locationId ?? ''}`, p]),
  );
  return [...byKey.values()];
}

export function stateKey(state: PublishState, type: PublishJobType): string {
  return type !== 'PUBLISH' && (JOB_STATES as readonly string[]).includes(state)
    ? `publish.state.${type.toLowerCase()}.${state}`
    : `publish.state.${state}`;
}

export function stepKey(step: PublishStep, type: PublishJobType): string {
  return type === 'UNPUBLISH' && step !== 'locations'
    ? `publish.step.unpublish.${step}`
    : `publish.step.${step}`;
}

export function problemKey(code: string, type: PublishJobType = 'PUBLISH'): string {
  if (type === 'ROLLBACK' && code === 'image_unavailable') {
    return 'publish.error.rollback.image_unavailable';
  }
  return `publish.error.${PUBLISH_ERROR_CODES.includes(code) ? code : 'other'}`;
}

/** Quick at first, then calmer: a publish normally takes a few seconds. */
export function pollDelay(check: number): number {
  return check < 10 ? 1000 : check < 30 ? 2000 : 5000;
}

/** Checks (about 30 seconds) after which the panel says that this publish is slow. */
export const SLOW_AFTER = 20;
