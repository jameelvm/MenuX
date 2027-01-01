import { Schedule, hoursAt } from './schedule';

/** Opening hours (D4-6, D7-7). Times below are given in UTC; New York is 5 hours behind in winter. */
describe('Menu hours', () => {
  const zone = 'America/New_York';
  const at = (schedule: Schedule | null, utc: string, timeZone: string | undefined = zone) => {
    const hours = hoursAt(schedule, timeZone, new Date(utc));
    const iso = (time: number | null | undefined) =>
      time == null ? null : new Date(time).toISOString().slice(0, 16);
    return hours && { open: hours.open, until: iso(hours.until), next: iso(hours.next) };
  };
  const lunch: Schedule = {
    weekly: [
      { day: 1, start: '11:00', end: '15:00' },
      { day: 3, start: '11:00', end: '15:00' },
    ],
    dateOverrides: [],
  };

  it('has nothing to say about a menu without a schedule: it is always available', () => {
    expect(at(null, '2026-12-28T17:00Z')).toBeNull();
  });

  it("uses the location's clock, not the phone's", () => {
    // Monday 28 December, 11:00 in New York is 16:00 UTC; the start counts, the end doesn't.
    expect(at(lunch, '2026-12-28T15:59Z')).toEqual({
      open: false,
      until: null,
      next: '2026-12-28T11:00',
    });
    expect(at(lunch, '2026-12-28T16:00Z')).toEqual({
      open: true,
      until: '2026-12-28T15:00',
      next: null,
    });
    expect(at(lunch, '2026-12-28T20:00Z')?.open).toBe(false);
    expect(at(lunch, '2026-12-28T07:30Z', 'Asia/Dubai')?.open).toBe(true);
  });

  it('finds the next opening on a later day, and a week later when today was the only day', () => {
    expect(at(lunch, '2026-12-28T21:00Z')?.next).toBe('2026-12-30T11:00');
    const mondays = { ...lunch, weekly: [lunch.weekly[0]] };
    expect(at(mondays, '2026-12-28T21:00Z')?.next).toBe('2027-01-04T11:00');
  });

  it('keeps an overnight window open after midnight; it belongs to the day it starts on', () => {
    const late: Schedule = {
      weekly: [{ day: 5, start: '22:00', end: '02:00' }],
      dateOverrides: [{ from: '2026-12-26', to: '2026-12-26', closed: true, windows: [] }],
    };
    // Friday 25 December 22:00 until Saturday 02:00, although Saturday itself is closed.
    expect(at(late, '2026-12-26T06:00Z')).toEqual({
      open: true,
      until: '2026-12-26T02:00',
      next: null,
    });
    expect(at(late, '2026-12-26T07:00Z')?.next).toBe('2027-01-01T22:00');
    // Thursday night has no window.
    expect(at(late, '2026-12-25T06:00Z')?.open).toBe(false);
  });

  it('follows the clock changes of the location (daylight saving)', () => {
    const sunday = { ...lunch, weekly: [{ day: 0, start: '11:00', end: '15:00' }] };
    // Forward on Sunday 14 March 2027: 11:00 is 15:00 UTC that day, and was 16:00 UTC a week before.
    expect(at(sunday, '2027-03-07T15:30Z')?.open).toBe(false);
    expect(at(sunday, '2027-03-14T14:59Z')?.open).toBe(false);
    expect(at(sunday, '2027-03-14T15:00Z')?.open).toBe(true);
    expect(at(sunday, '2027-03-14T19:00Z')?.open).toBe(false);
    // Back on Sunday 7 November 2027.
    expect(at(sunday, '2027-11-07T15:59Z')?.open).toBe(false);
    expect(at(sunday, '2027-11-07T16:00Z')?.open).toBe(true);

    // The night itself, open from Saturday 22:00 to 02:30.
    const night = { ...lunch, weekly: [{ day: 6, start: '22:00', end: '02:30' }] };
    expect(at(night, '2027-03-14T06:59Z')?.open).toBe(true); // 01:59
    expect(at(night, '2027-03-14T07:00Z')?.open).toBe(false); // the clock jumps to 03:00
    expect(at(night, '2027-11-07T06:30Z')?.open).toBe(true); // 01:30 for the second time
    expect(at(night, '2027-11-07T07:30Z')?.open).toBe(false); // 02:30
  });

  it('replaces the weekly hours on the dates of an override', () => {
    const holidays: Schedule = {
      weekly: lunch.weekly,
      dateOverrides: [
        { from: '2026-12-28', to: '2027-01-10', closed: true, windows: [] },
        {
          from: '2027-01-11',
          to: '2027-01-11',
          closed: false,
          windows: [{ start: '18:00', end: '21:00' }],
        },
      ],
    };
    expect(at(holidays, '2026-12-28T17:00Z')).toEqual({
      open: false,
      until: null,
      next: '2027-01-11T18:00',
    });
    expect(at(holidays, '2027-01-11T17:00Z')?.open).toBe(false);
    expect(at(holidays, '2027-01-11T23:30Z')?.until).toBe('2027-01-11T21:00');
  });

  it('is open all day without weekly hours, except on override dates', () => {
    const closedOnce: Schedule = {
      weekly: [],
      dateOverrides: [{ from: '2026-12-25', to: '2026-12-25', closed: true, windows: [] }],
    };
    expect(at(closedOnce, '2026-12-25T17:00Z')?.next).toBe('2026-12-26T00:00');
    expect(at(closedOnce, '2026-12-25T03:00Z')?.until).toBe('2026-12-25T00:00');
    // Days on end: no closing time worth mentioning.
    expect(at(closedOnce, '2026-12-27T17:00Z')).toEqual({ open: true, until: null, next: null });
  });

  it('joins windows that touch', () => {
    const split: Schedule = {
      weekly: [
        { day: 1, start: '11:00', end: '15:00' },
        { day: 1, start: '15:00', end: '22:00' },
      ],
      dateOverrides: [],
    };
    expect(at(split, '2026-12-28T17:00Z')?.until).toBe('2026-12-28T22:00');
  });

  it('names no opening that is more than a year away (closed until further notice)', () => {
    const never: Schedule = {
      weekly: [],
      dateOverrides: [{ from: '2026-12-01', to: '9999-12-31', closed: true, windows: [] }],
    };
    expect(at(never, '2026-12-28T17:00Z')).toEqual({ open: false, until: null, next: null });
  });

  it('says nothing when the time zone is missing or unknown to the browser', () => {
    expect(hoursAt(lunch, undefined, new Date())).toBeNull();
    expect(at(lunch, '2026-12-28T17:00Z', 'Mars/Base')).toBeNull();
  });
});
