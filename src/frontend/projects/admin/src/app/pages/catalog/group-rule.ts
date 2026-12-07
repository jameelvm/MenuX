import { ModifierGroup } from '../../core/catalog';
import { I18n } from '../../core/i18n';

/** Short rule text for a modifier group: "Required · choose 1", "Optional · up to 2" … */
export function groupRule(
  group: Pick<ModifierGroup, 'minSelections' | 'maxSelections'>,
  i18n: I18n,
): string {
  const min = String(group.minSelections);
  const max = String(group.maxSelections);
  if (group.minSelections === 0) {
    return i18n.t('group.rule.optional', { max });
  }
  return group.minSelections === group.maxSelections
    ? i18n.t('group.rule.required', { min })
    : i18n.t('group.rule.requiredRange', { min, max });
}
