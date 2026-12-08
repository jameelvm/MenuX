import { ScheduleForm, isOvernight, toSchedule, toScheduleForm } from './schedule-form';

const empty = (): ScheduleForm => ({ ...toScheduleForm(null), enabled: true });

describe('schedule form', () => {
  it('no schedule means always available', () => {
    expect(toScheduleForm(null).enabled).toBe(false);
    expect(toSchedule(toScheduleForm(null))).toEqual({ schedule: null, errors: null });
    expect(toSchedule(empty())).toEqual({ schedule: null, errors: null });
  });

  it('round-trips weekly hours in Monday-to-Sunday order and overrides', () => {
    const schedule = {
      weekly: [
        { day: 'mon' as const, start: '09:00', end: '17:00' },
        { day: 'fri' as const, start: '22:00', end: '02:00' },
      ],
      dateOverrides: [{ from: '2026-12-24', to: '2026-12-26', closed: true, windows: [] }],
    };
    const form = toScheduleForm(schedule);
    expect(form.enabled).toBe(true);
    expect(toSchedule(form)).toEqual({ schedule, errors: null });
  });

  it('flags overnight windows', () => {
    expect(isOvernight({ start: '22:00', end: '02:00' })).toBe(true);
    expect(isOvernight({ start: '09:00', end: '17:00' })).toBe(false);
    expect(isOvernight({ start: '', end: '02:00' })).toBe(false);
  });

  it('uses the API field names, counting weekly windows over the flattened list', () => {
    const form = empty();
    form.weekly.mon.push({ start: '09:00', end: '12:00' });
    form.weekly.tue.push({ start: '10:00', end: '10:00' });
    form.weekly.sun.push({ start: '25:00', end: '10:00' });
    const result = toSchedule(form);
    expect(result.errors).toEqual({
      'schedule.weekly[1]': { key: 'schedule.error.sameTime' },
      'schedule.weekly[2]': { key: 'schedule.error.time' },
    });
  });

  it('checks override dates, hours and overlap', () => {
    const form = empty();
    form.overrides.push({ from: '2026-12-26', to: '2026-12-24', closed: true, windows: [] });
    form.overrides.push({ from: '2026-12-01', to: '2026-12-01', closed: false, windows: [] });
    form.overrides.push({
      from: '2026-11-01',
      to: '2026-11-05',
      closed: false,
      windows: [{ start: '08:00', end: '08:00' }],
    });
    form.overrides.push({ from: '2026-11-05', to: '2026-11-06', closed: true, windows: [] });
    expect(toSchedule(form).errors).toEqual({
      'schedule.dateOverrides[0]': { key: 'schedule.error.dates' },
      'schedule.dateOverrides[1]': { key: 'schedule.error.overrideHours' },
      'schedule.dateOverrides[2].windows[0]': { key: 'schedule.error.sameTime' },
      'schedule.dateOverrides': { key: 'schedule.error.overlap' },
    });
  });

  it('drops the hours of a closed override', () => {
    const form = empty();
    form.overrides.push({
      from: '2026-12-25',
      to: '2026-12-25',
      closed: true,
      windows: [{ start: 'x', end: 'y' }],
    });
    expect(toSchedule(form).schedule?.dateOverrides[0].windows).toEqual([]);
  });

  it('limits the number of entries', () => {
    const form = empty();
    for (let i = 0; i < 51; i++) {
      form.weekly.mon.push({ start: '09:00', end: '10:00' });
    }
    expect(toSchedule(form).errors?.['schedule']).toEqual({
      key: 'schedule.error.tooMany',
      params: { max: '50' },
    });
  });
});
