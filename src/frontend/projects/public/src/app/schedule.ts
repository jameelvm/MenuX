/**
 * When a menu is offered (D4-6, D7-7), as the manifest has it. Times are the location's local time. `day` is the
 * weekday from 0 (Sunday). A window whose end is before its start runs past midnight and belongs to the day it starts on.
 */
export interface TimeWindow {
  readonly start: string;
  readonly end: string;
}

export interface Schedule {
  readonly weekly: readonly (TimeWindow & { readonly day: number })[];
  readonly dateOverrides: readonly {
    readonly from: string;
    readonly to: string;
    readonly closed: boolean;
    readonly windows: readonly TimeWindow[];
  }[];
}

/**
 * Times here are the location's wall clock written as if it were UTC, so a day is always 24 hours and nothing depends on
 * the phone's time zone.
 */
export interface Hours {
  readonly open: boolean;
  /** When it closes, if that is within a day. */
  readonly until: number | null;
  /** When a closed menu opens next; null when none is planned within a year. */
  readonly next: number | null;
  /** The location's time now. */
  readonly now: number;
}

const MINUTE = 60_000;
const DAY = 24 * 60 * MINUTE;

/** Null when there is nothing to say: no schedule (always available), or a time zone the browser doesn't know. */
export function hoursAt(
  schedule: Schedule | null | undefined,
  timeZone: string | undefined,
  time: Date,
): Hours | null {
  const now = schedule && timeZone ? wallClock(time, timeZone) : null;
  if (!schedule || now === null) {
    return null;
  }
  const windows = daysToCheck(schedule, now).flatMap((day) => windowsOf(schedule, day));
  let until = now;
  for (let more = true; more;) {
    const next = windows.find(([start, end]) => start <= until && until < end);
    more = !!next;
    until = next ? next[1] : until;
  }
  const open = until > now;
  const starts = windows
    .map(([start]) => start)
    .filter((start) => start > now && start < now + 366 * DAY);
  return {
    open,
    until: open && until - now <= DAY ? until : null,
    next: !open && starts.length ? Math.min(...starts) : null,
    now,
  };
}

/**
 * Yesterday (its windows can run past midnight) and the next week. Weekly hours repeat, so beyond that only an override
 * changes anything: its first day and the week after it.
 */
function daysToCheck(schedule: Schedule, now: number): number[] {
  const today = now - (now % DAY);
  const week = (from: number) => Array.from({ length: 8 }, (_, i) => from + i * DAY);
  const days = [
    today - DAY,
    ...week(today),
    ...schedule.dateOverrides.flatMap((o) => [date(o.from), ...week(date(o.to) + DAY)]),
  ];
  return [...new Set(days)].filter((day) => day >= today - DAY);
}

function windowsOf(schedule: Schedule, day: number): (readonly [number, number])[] {
  const override = schedule.dateOverrides.find((o) => date(o.from) <= day && day <= date(o.to));
  if (!override && !schedule.weekly.length) {
    return [[day, day + DAY]];
  }
  const windows = override
    ? override.closed
      ? []
      : override.windows
    : schedule.weekly.filter((w) => w.day === new Date(day).getUTCDay());
  return windows.map(({ start, end }) => {
    const from = clock(start);
    const to = clock(end);
    return [day + from, day + (to <= from ? to + DAY : to)];
  });
}

const date = (text: string) => Date.parse(`${text}T00:00Z`);

function clock(text: string): number {
  const [hours, minutes] = text.split(':').map(Number);
  return (hours * 60 + minutes) * MINUTE;
}

function wallClock(time: Date, timeZone: string): number | null {
  try {
    const parts = new Intl.DateTimeFormat('en-US', {
      timeZone,
      hourCycle: 'h23',
      year: 'numeric',
      month: 'numeric',
      day: 'numeric',
      hour: 'numeric',
      minute: 'numeric',
    }).formatToParts(time);
    const value = (type: string) => Number(parts.find((p) => p.type === type)?.value);
    return Date.UTC(
      value('year'),
      value('month') - 1,
      value('day'),
      value('hour'),
      value('minute'),
    );
  } catch {
    return null;
  }
}
