/**
 * Ordering for drag-and-drop and the move buttons. The API places a moved entry *after* another one, or at
 * the top when `afterId` is null; these helpers turn "drop before/after X" or "one up/down" into that.
 */

export type MoveTarget = { readonly afterId: string | null } | null;

/**
 * Where to move `movingId` so it lands before or after `targetId` in `ids` (the destination list in display
 * order, which may or may not contain `movingId`). Returns null when nothing would change.
 */
export function placeRelative(
  ids: readonly string[],
  movingId: string,
  targetId: string | null,
  position: 'before' | 'after',
): MoveTarget {
  const others = ids.filter((id) => id !== movingId);
  let index: number; // insertion index in `others`
  if (targetId === null || targetId === movingId) {
    if (targetId === movingId) {
      return null;
    }
    index = position === 'before' ? 0 : others.length;
  } else {
    const at = others.indexOf(targetId);
    if (at < 0) {
      return null;
    }
    index = position === 'before' ? at : at + 1;
  }
  const afterId = index === 0 ? null : others[index - 1];
  return unchanged(ids, movingId, afterId) ? null : { afterId };
}

/** One step up or down within the same list; null at the edge. */
export function step(ids: readonly string[], movingId: string, direction: -1 | 1): MoveTarget {
  const at = ids.indexOf(movingId);
  const to = at + direction;
  if (at < 0 || to < 0 || to >= ids.length) {
    return null;
  }
  const others = ids.filter((id) => id !== movingId);
  return { afterId: to === 0 ? null : others[to - 1] };
}

/** True when moving after `afterId` keeps the list as it is (only meaningful within the same list). */
function unchanged(ids: readonly string[], movingId: string, afterId: string | null): boolean {
  const at = ids.indexOf(movingId);
  if (at < 0) {
    return false;
  }
  return afterId === null ? at === 0 : ids[at - 1] === afterId;
}
