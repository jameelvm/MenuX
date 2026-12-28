import { DOCUMENT } from '@angular/common';
import { Component, computed, effect, inject, input } from '@angular/core';
import { DesignTypography } from '../../core/menus';

/** A set of colours as three overlapping dots: paper, main colour, decoration. */
@Component({
  selector: 'adm-palette-dots',
  template: `
    <svg class="palette-dots" viewBox="0 0 52 24" aria-hidden="true">
      <circle cx="12" cy="12" r="11" [attr.fill]="colors()['background']" />
      <circle cx="26" cy="12" r="11" [attr.fill]="colors()['header'] ?? colors()['heading']" />
      <circle cx="40" cy="12" r="11" [attr.fill]="colors()['ornament']" />
    </svg>
  `,
})
export class PaletteDots {
  readonly colors = input.required<Readonly<Record<string, string>>>();
}

/** The owner's own words in one language of the menu. */
export interface SampleText {
  readonly arabic: boolean;
  readonly title: string;
  readonly dish: string;
  readonly price: string;
}

/**
 * A font combination in its real fonts: "Aa", or the owner's own menu name, a dish and its price in each language. The
 * fonts come from the guest app's stylesheet for the combination (`designs/type`), so sample and menu can't differ; the
 * browser downloads only the files of samples that are shown.
 */
@Component({
  selector: 'adm-font-sample',
  template: `
    @if (texts(); as list) {
      @for (text of list; track text.arabic) {
        <span
          class="font-sample"
          [dir]="text.arabic ? 'rtl' : 'ltr'"
          [style.font-family]="family(text.arabic, 'text')"
        >
          <span class="font-sample-title" [style.font-family]="family(text.arabic, 'heading')">{{
            text.title
          }}</span>
          @if (text.dish) {
            <span class="font-sample-dish">
              <span>{{ text.dish }}</span>
              <bdi>{{ text.price }}</bdi>
            </span>
          }
        </span>
      }
    } @else {
      <span class="font-aa" aria-hidden="true" [style.font-family]="family(false, 'heading')"
        >Aa</span
      >
    }
  `,
})
export class FontSample {
  readonly font = input.required<DesignTypography>();
  readonly texts = input<readonly SampleText[]>();

  private readonly name = computed(() => `${this.font().key}-${this.font().version}`);

  constructor() {
    const { head } = inject(DOCUMENT);
    effect(() => {
      const href = `/preview/type-${this.name()}.css`;
      if (!head.querySelector(`link[href="${href}"]`)) {
        const link = head.ownerDocument.createElement('link');
        link.rel = 'stylesheet';
        link.href = href;
        head.append(link);
      }
    });
  }

  protected family(arabic: boolean, role: 'heading' | 'text'): string {
    return `'${this.name()} ${arabic ? 'ar' : 'en'} ${role}', sans-serif`;
  }
}
