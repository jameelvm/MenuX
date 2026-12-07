import { Component, computed, inject } from '@angular/core';
import { I18n, TranslatePipe } from '../core/i18n';

/** Switches the interface between English and Arabic; the label is written in the target language. */
@Component({
  selector: 'adm-language-toggle',
  imports: [TranslatePipe],
  template: `
    <button
      type="button"
      class="btn btn-quiet btn-small"
      (click)="i18n.toggle()"
      [attr.aria-label]="'lang.switchToLabel' | t"
    >
      <svg
        class="icon"
        viewBox="0 0 24 24"
        fill="none"
        stroke="currentColor"
        stroke-width="1.8"
        stroke-linecap="round"
        stroke-linejoin="round"
        aria-hidden="true"
      >
        <circle cx="12" cy="12" r="9" />
        <path d="M3 12h18" />
        <path d="M12 3a14 14 0 0 1 0 18a14 14 0 0 1 0-18" />
      </svg>
      <span [attr.lang]="target()">{{ 'lang.switchTo' | t }}</span>
    </button>
  `,
})
export class LanguageToggle {
  protected readonly i18n = inject(I18n);
  protected readonly target = computed(() => (this.i18n.lang() === 'ar' ? 'en' : 'ar'));
}
