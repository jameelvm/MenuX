import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Type } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import ar from '../../../../public/i18n/ar.json';
import en from '../../../../public/i18n/en.json';
import { I18n } from '../../core/i18n';
import { REFRESH_MS } from './auto-refresh';
import { DeletionDetail, STAGE_MODULES } from './deletion-detail';
import { DeletionList } from './deletion-list';

const LIST = '/api/platform/deletions';
const row = (over: object = {}) => ({
  businessId: 'b1',
  name: 'Café Nour',
  state: 'erasing',
  needsAttention: false,
  requestedAt: '2026-11-20T10:00:00Z',
  eraseAfter: '2026-12-20T10:00:00Z',
  startedAt: '2026-12-20T10:05:00Z',
  completedAt: null,
  stagesDone: 2,
  stagesTotal: 7,
  stages: [],
  ...over,
});
const stage = (over: object = {}) => ({
  module: 'identity',
  state: 'retrying',
  check: null,
  needsAttention: false,
  startedAt: '2026-12-20T10:06:00Z',
  completedAt: null,
  nextAttemptAt: '2026-12-20T10:30:00Z',
  failuresInARow: 1,
  totalFailures: 1,
  lastFailedAt: '2026-12-20T10:07:00Z',
  lastFailureCode: 'login_service_unavailable',
  ...over,
});

describe('Tenant Deletion Monitor', () => {
  let fixture: ComponentFixture<unknown>;
  let http: HttpTestingController;
  const root = () => fixture.nativeElement as HTMLElement;

  beforeEach(async () => {
    localStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    const init = TestBed.inject(I18n).init();
    http.expectOne('/i18n/en.json').flush(en);
    await init;
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
    http.verify();
  });

  async function settle(): Promise<void> {
    await vi.advanceTimersByTimeAsync(0);
    fixture.detectChanges();
  }

  async function open(type: Type<unknown>, url: string, body: object): Promise<void> {
    fixture = TestBed.createComponent(type);
    if (type === DeletionDetail) {
      fixture.componentRef.setInput('businessId', 'b1');
    }
    fixture.detectChanges();
    await settle();
    http.expectOne(url).flush(body);
    await settle();
  }

  it('lists deletions and never offers an action', async () => {
    await open(DeletionList, LIST, {
      items: [
        row({ needsAttention: true }),
        row({ businessId: 'b2', state: 'waiting' }),
        row({
          businessId: 'b3',
          name: null,
          state: 'completed',
          completedAt: '2026-12-21T10:00:00Z',
        }),
      ],
      hasMore: false,
    });
    const text = root().textContent!;
    expect(text).toContain('Needs attention');
    expect(text).toContain('2 of 7 steps done');
    expect(text).toContain('Erased business');
    expect(text).toContain('b3');
    expect(root().querySelector('button')).toBeNull();
  });

  it('refreshes by itself, marks it as a refresh, and keeps the last answer when one fails', async () => {
    await open(DeletionList, LIST, { items: [row()], hasMore: false });
    await vi.advanceTimersByTimeAsync(REFRESH_MS);
    http
      .expectOne(`${LIST}?refresh=true`)
      .flush({ items: [row({ stagesDone: 3 })], hasMore: false });
    await settle();
    expect(root().textContent).toContain('3 of 7 steps done');

    await vi.advanceTimersByTimeAsync(REFRESH_MS);
    http.expectOne(`${LIST}?refresh=true`).flush({}, { status: 503, statusText: 'x' });
    await settle();
    expect(root().querySelector('[role=alert]')).not.toBeNull();
    expect(root().textContent).toContain('3 of 7 steps done');

    fixture.destroy();
    await vi.advanceTimersByTimeAsync(REFRESH_MS * 2); // verify(): no more requests
  });

  it('shows the stages, the next attempt and a plain reason instead of a code', async () => {
    await open(
      DeletionDetail,
      `${LIST}/b1`,
      row({
        needsAttention: true,
        stages: [
          stage({ module: 'publishing', state: 'checking', check: 2, totalFailures: 0 }),
          stage({ needsAttention: true, totalFailures: 3 }),
          stage({ module: 'media', lastFailureCode: 'something_new' }),
        ],
      }),
    );
    const stages = Array.from(root().querySelectorAll('.deletion-stage'), (s) => s.textContent!);
    expect(stages).toHaveLength(3);
    expect(stages[0]).toContain('Second check');
    expect(stages[1]).toContain('Failed 3 times');
    expect(stages[1]).toContain("login service didn't answer");
    expect(stages[1]).not.toContain('login_service_unavailable');
    expect(stages[2]).toContain('unexpected');
    expect(root().querySelector('.deletion-stages button')).toBeNull();
  });

  it('explains the pause before the first step, unless it is overdue', async () => {
    const first = { module: 'publishing', state: 'waiting', startedAt: null, totalFailures: 0 };
    await open(DeletionDetail, `${LIST}/b1`, row({ stages: [stage(first)] }));
    expect(root().querySelector('.deletion-stage')!.textContent).toContain('Safety pause');
    await vi.advanceTimersByTimeAsync(REFRESH_MS);
    http
      .expectOne(`${LIST}/b1?refresh=true`)
      .flush(row({ stages: [stage({ ...first, needsAttention: true })] }));
    await settle();
    expect(root().querySelector('.deletion-stage')!.textContent).not.toContain('Safety pause');
  });

  it('shows only the dates of a completed deletion, and says when one is gone', async () => {
    await open(
      DeletionDetail,
      `${LIST}/b1`,
      row({ name: null, state: 'completed', completedAt: '2026-12-21T10:00:00Z' }),
    );
    expect(root().querySelector('.deletion-stages')).toBeNull();
    expect(root().querySelector('h1')!.textContent).toContain('Erased business');
    await vi.advanceTimersByTimeAsync(REFRESH_MS);
    http.expectOne(`${LIST}/b1?refresh=true`).flush({}, { status: 404, statusText: 'x' });
    await settle();
    expect(root().querySelector('.facts')).toBeNull();
    expect(root().querySelector('[role=alert]')!.textContent).toContain('cancelled');
  });

  it('has a text in both languages for every key built at run time', () => {
    const keys = [
      ...['waiting', 'erasing', 'finishing', 'completed'].map((s) => `state.${s}`),
      ...['waiting', 'waiting_for_publishing', 'running', 'checking', 'retrying', 'done'].map(
        (s) => `stage.${s}`,
      ),
      ...[
        'storage_unavailable',
        'login_service_unavailable',
        'database_unavailable',
        'timeout',
        'unexpected',
      ].map((s) => `failure.${s}`),
      ...STAGE_MODULES.map((m) => `module.${m}`),
      'stage.pause',
      'check.1',
      'check.2',
    ];
    for (const dictionary of [en, ar] as Record<string, string>[]) {
      expect(keys.filter((key) => !dictionary[`deletions.${key}`])).toEqual([]);
    }
  });
});
