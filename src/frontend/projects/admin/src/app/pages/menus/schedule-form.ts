import { DateOverride, Schedule, WEEKDAYS, Weekday } from '../../core/menus';
import { ClientError } from '../catalog/item-form';

/**
 * Editable schedule (FR-MENU-06, D4-6): weekly hours per day and date-range overrides. Times are local to
 * each assigned location; a window ending before it starts runs overnight; an override replaces the
 * weekly hours on its dates and is either closed or has its own hours; no schedule = always available.
 */
export interface ScheduleForm {
  /** false = no schedule (always available). */
  enabled: boolean;
  weekly: Record<Weekday, WindowForm[]>;
  overrides: OverrideForm[];
}

export interface WindowForm {
  start: string;
  end: string;
}

export interface OverrideForm {
  from: string;
  to: string;
  closed: boolean;
  windows: WindowForm[];
}

export const MAX_ENTRIES = 50;
const CLOCK = /^([01]\d|2[0-3]):[0-5]\d$/;
const DATE = /^\d{4}-\d{2}-\d{2}$/;

export function toScheduleForm(schedule: Schedule | null): ScheduleForm {
  const weekly = Object.fromEntries(WEEKDAYS.map((d) => [d, [] as WindowForm[]])) as Record<
    Weekday,
    WindowForm[]
  >;
  for (const window of schedule?.weekly ?? []) {
    weekly[window.day]?.push({ start: window.start, end: window.end });
  }
  return {
    enabled: !!schedule && (schedule.weekly.length > 0 || schedule.dateOverrides.length > 0),
    weekly,
    overrides: (schedule?.dateOverrides ?? []).map((o) => ({
      from: o.from,
      to: o.to,
      closed: o.closed,
      windows: o.windows.map((w) => ({ start: w.start, end: w.end })),
    })),
  };
}

/** True when the window runs past midnight (22:00–02:00). */
export function isOvernight(window: WindowForm): boolean {
  return CLOCK.test(window.start) && CLOCK.test(window.end) && window.end < window.start;
}

/**
 * Mirrors the API's schedule checks so the person gets an answer before saving. Error keys use the API's
 * field names (`schedule.weekly[3]`, `schedule.dateOverrides[1].windows[0]`), with the weekly index
 * counted over the flattened list in Monday-to-Sunday order, as sent.
 */
export function toSchedule(
  form: ScheduleForm,
):
  | { schedule: Schedule | null; errors: null }
  | { schedule: null; errors: Record<string, ClientError> } {
  if (!form.enabled) {
    return { schedule: null, errors: null };
  }
  const errors: Record<string, ClientError> = {};
  const weekly: Schedule['weekly'][number][] = [];
  for (const day of WEEKDAYS) {
    for (const window of form.weekly[day]) {
      const field = `schedule.weekly[${weekly.length}]`;
      const problem = windowProblem(window);
      if (problem) {
        errors[field] = { key: problem };
      }
      weekly.push({ day, start: window.start, end: window.end });
    }
  }

  const overrides: DateOverride[] = [];
  form.overrides.forEach((o, i) => {
    const field = `schedule.dateOverrides[${i}]`;
    if (!DATE.test(o.from) || !DATE.test(o.to) || o.to < o.from) {
      errors[field] = { key: 'schedule.error.dates' };
    } else if (!o.closed && o.windows.length === 0) {
      errors[field] = { key: 'schedule.error.overrideHours' };
    }
    o.windows.forEach((w, j) => {
      const problem = o.closed ? null : windowProblem(w);
      if (problem) {
        errors[`${field}.windows[${j}]`] = { key: problem };
      }
    });
    overrides.push({
      from: o.from,
      to: o.to,
      closed: o.closed,
      windows: o.closed ? [] : o.windows.map((w) => ({ start: w.start, end: w.end })),
    });
  });

  const sorted = overrides
    .map((o, i) => ({ ...o, i }))
    .filter((o) => DATE.test(o.from) && DATE.test(o.to))
    .sort((a, b) => a.from.localeCompare(b.from));
  for (let k = 1; k < sorted.length; k++) {
    if (sorted[k].from <= sorted[k - 1].to) {
      errors['schedule.dateOverrides'] = { key: 'schedule.error.overlap' };
      break;
    }
  }

  if (weekly.length > MAX_ENTRIES || overrides.length > MAX_ENTRIES) {
    errors['schedule'] = { key: 'schedule.error.tooMany', params: { max: String(MAX_ENTRIES) } };
  }

  if (Object.keys(errors).length > 0) {
    return { schedule: null, errors };
  }
  // Enabled but empty is the same as no schedule (always available).
  if (weekly.length === 0 && overrides.length === 0) {
    return { schedule: null, errors: null };
  }
  return { schedule: { weekly, dateOverrides: overrides }, errors: null };
}

function windowProblem(window: WindowForm): string | null {
  if (!CLOCK.test(window.start) || !CLOCK.test(window.end)) {
    return 'schedule.error.time';
  }
  return window.start === window.end ? 'schedule.error.sameTime' : null;
}
