import { placeRelative, step } from './menu-order';

describe('placeRelative', () => {
  const ids = ['a', 'b', 'c', 'd'];

  it('drops before the first entry as "to the top"', () => {
    expect(placeRelative(ids, 'c', 'a', 'before')).toEqual({ afterId: null });
  });

  it('drops after an entry', () => {
    expect(placeRelative(ids, 'a', 'c', 'after')).toEqual({ afterId: 'c' });
  });

  it('drops before an entry further down', () => {
    expect(placeRelative(ids, 'a', 'd', 'before')).toEqual({ afterId: 'c' });
  });

  it('returns null when the order would not change', () => {
    expect(placeRelative(ids, 'b', 'a', 'after')).toBeNull();
    expect(placeRelative(ids, 'b', 'c', 'before')).toBeNull();
    expect(placeRelative(ids, 'b', 'b', 'after')).toBeNull();
    expect(placeRelative(ids, 'a', null, 'before')).toBeNull();
  });

  it('moves into another list (the moving id is not in it)', () => {
    expect(placeRelative(['x', 'y'], 'a', 'x', 'before')).toEqual({ afterId: null });
    expect(placeRelative(['x', 'y'], 'a', 'y', 'after')).toEqual({ afterId: 'y' });
    expect(placeRelative([], 'a', null, 'after')).toEqual({ afterId: null });
  });

  it('drops at the end of a list', () => {
    expect(placeRelative(ids, 'a', null, 'after')).toEqual({ afterId: 'd' });
  });

  it('ignores an unknown target', () => {
    expect(placeRelative(ids, 'a', 'z', 'after')).toBeNull();
  });
});

describe('step', () => {
  const ids = ['a', 'b', 'c'];

  it('moves up and down one place', () => {
    expect(step(ids, 'c', -1)).toEqual({ afterId: 'a' });
    expect(step(ids, 'b', -1)).toEqual({ afterId: null });
    expect(step(ids, 'a', 1)).toEqual({ afterId: 'b' });
    expect(step(ids, 'b', 1)).toEqual({ afterId: 'c' });
  });

  it('returns null at the edges and for unknown ids', () => {
    expect(step(ids, 'a', -1)).toBeNull();
    expect(step(ids, 'c', 1)).toBeNull();
    expect(step(ids, 'z', 1)).toBeNull();
  });
});
