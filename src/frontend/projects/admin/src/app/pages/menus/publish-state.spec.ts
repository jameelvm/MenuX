import { Publication, PublishJob, PublishJobStatus } from '../../core/publishing';
import {
  PublishFacts,
  distinctProblems,
  isFinished,
  pollDelay,
  problemKey,
  publishState,
  stepStates,
} from './publish-state';

const job = (status: PublishJobStatus, draftVersion = 5) =>
  ({ status, draftVersion }) as PublishJob;

const facts = (
  status: Publication['status'],
  changes: boolean,
  over: Partial<PublishFacts> = {},
): PublishFacts => ({
  publication: { status } as Publication,
  job: null,
  draftVersion: 5,
  hasUnpublishedChanges: changes,
  settling: false,
  ...over,
});

describe('publishState', () => {
  it('describes a menu without a job by its publication and its flag', () => {
    expect(publishState(facts('NOT_PUBLISHED', true))).toBe('draft');
    expect(publishState(facts('UNPUBLISHED', true))).toBe('offline');
    expect(publishState(facts('LIVE', true))).toBe('changes');
    expect(publishState(facts('LIVE', false))).toBe('live');
  });

  it('tells a restored version apart from a draft waiting to be published', () => {
    const restored = { status: 'LIVE', rolledBackTo: 1 } as Publication;
    const state = (changes: boolean) =>
      publishState(facts('LIVE', changes, { publication: restored }));
    expect(state(true)).toBe('restored');
    expect(state(false)).toBe('live'); // the draft is the same as the restored version
  });

  it('keeps committed and live apart (D5-19)', () => {
    const state = (status: PublishJobStatus) =>
      publishState(facts('LIVE', true, { job: job(status) }));
    expect(state('REQUESTED')).toBe('publishing');
    expect(state('BUILDING')).toBe('publishing');
    expect(state('COMMITTED')).toBe('committed');
    expect(state('FAILED')).toBe('failed');
    expect(state('SUPERSEDED')).toBe('superseded');
  });

  it('shows the result, not the old flag, while the flag catches up', () => {
    const settling = { settling: true };
    expect(publishState(facts('LIVE', true, { job: job('LIVE'), ...settling }))).toBe('live');
    expect(publishState(facts('LIVE', true, { job: job('UNCHANGED'), ...settling }))).toBe(
      'unchanged',
    );
  });

  it('shows newer changes after a publish', () => {
    const editedMeanwhile = facts('LIVE', true, { job: job('LIVE', 4), settling: true });
    expect(publishState(editedMeanwhile)).toBe('changes');
    expect(publishState(facts('LIVE', true, { job: job('LIVE') }))).toBe('changes');
    expect(publishState(facts('LIVE', true, { job: job('UNCHANGED') }))).toBe('changes');
  });
});

describe('publishing progress', () => {
  it('follows the job status', () => {
    expect(stepStates('REQUESTED')).toEqual(['current', 'waiting', 'waiting']);
    expect(stepStates('BUILDING')).toEqual(['current', 'waiting', 'waiting']);
    expect(stepStates('COMMITTED')).toEqual(['done', 'current', 'waiting']);
    expect(stepStates('LIVE')).toEqual(['done', 'done', 'done']);
    expect(stepStates('FAILED')).toBeNull();
    expect(stepStates(undefined)).toBeNull();
  });

  it('treats a committed job as unfinished', () => {
    expect(isFinished('COMMITTED')).toBe(false);
    expect(isFinished('LIVE')).toBe(true);
    expect(isFinished('SUPERSEDED')).toBe(true);
  });

  it('polls less often over time', () => {
    expect([pollDelay(0), pollDelay(10), pollDelay(30)]).toEqual([1000, 2000, 5000]);
  });
});

describe('publishing problems', () => {
  it('lists an item once per problem', () => {
    const problem = (code: string, itemId: string) => ({
      code,
      itemId,
      message: '',
      locationId: null,
    });
    const list = [
      problem('price_missing', 'a'),
      problem('price_missing', 'a'),
      problem('item_archived', 'a'),
      problem('price_missing', 'b'),
    ];
    expect(distinctProblems(list)).toHaveLength(3);
  });

  it('has a general text for an unknown code', () => {
    expect(problemKey('price_missing')).toBe('publish.error.price_missing');
    expect(problemKey('something_new')).toBe('publish.error.other');
  });
});
