import { Component } from '@angular/core';
import { Thumb } from './thumb';

@Component({
  selector: 'adm-contemporary-arabic-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      @let c = colors();
      <path [attr.fill]="c['header']" d="M0 0h120v84H0z" />
      <path
        fill="none"
        [attr.stroke]="c['ornament']"
        stroke-width=".7"
        d="M4 0l8 8 8-8M0 4l8 8-8 8M12 8l8 8 8-8-8-8M100 0l8 8 8-8M120 4l-8 8 8 8M108 8l-8 8-8-8 8-8"
      />
      <path
        [attr.fill]="c['header']"
        [attr.stroke]="c['ornament']"
        d="M0 24c2-6 8-6 14-7C34 15 50 16 60 4c10 12 26 11 46 13 6 1 12 1 14 7"
      />
      <path [attr.fill]="c['onDark']" d="M38 19h44v5H38z" />
      <path
        [attr.fill]="c['background']"
        [attr.stroke]="c['ornament']"
        d="M5 37q0-7 7-7h96q7 0 7 7v33c-2 6-8 5-12 6-20 2-34 0-43 7-9-7-23-5-43-7-4-1-10 0-12-6z"
      />
      <path fill="none" [attr.stroke]="c['ornament']" d="M42 35h36l4 4-4 4H42l-4-4z" />
      <path [attr.fill]="c['heading']" d="M48 37.5h24v3H48z" />
      <path
        [attr.fill]="c['text']"
        d="M14 49h26v3H14zM14 57h20v3H14zM14 65h24v3H14zM98 49h8v3h-8zM98 57h8v3h-8zM98 65h8v3h-8z"
      />
    </svg>
  `,
})
export class ContemporaryArabicThumb extends Thumb {}
