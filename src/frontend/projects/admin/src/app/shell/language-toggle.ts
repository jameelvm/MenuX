import { Component, computed, inject } from '@angular/core';
import { I18n, TranslatePipe } from '../core/i18n';

/** Switches the interface between English and Arabic; the label is written in the target language. */
@Component({
  selector: 'adm-language-toggle',
  imports: [TranslatePipe],
  template: `
    <button
      type="button"
      class="btn btn-quiet"
      (click)="i18n.toggle()"
      [attr.aria-label]="'lang.switchToLabel' | t"
    >
      <span [attr.lang]="target()">{{ 'lang.switchTo' | t }}</span>
    </button>
  `,
})
export class LanguageToggle {
  protected readonly i18n = inject(I18n);
  protected readonly target = computed(() => (this.i18n.lang() === 'ar' ? 'en' : 'ar'));
}
