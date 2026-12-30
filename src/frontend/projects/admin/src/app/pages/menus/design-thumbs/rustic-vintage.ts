import { Component } from '@angular/core';
import { Thumb } from './thumb';

@Component({
  selector: 'adm-rustic-vintage-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      @let c = colors();
      <path [attr.fill]="c['background']" d="M0 0h120v84H0z" />
      <path
        fill="none"
        [attr.stroke]="c['ornament']"
        d="M0 13c18-9 34-7 50 0s46 6 70-4M8 22l26-6M34 23l12-7M60 23v-7M86 23l-12-7M112 22l-26-6M0 82c30-9 80-9 120 0"
      />
      <path
        [attr.fill]="c['ornament']"
        d="M62 8h16v8H62zM60 8l4-4h12l4 4zM52 16c-3-5-2-9 0-13 2 4 3 8 0 13zM90 15c-2-4-2-7 0-10 2 3 2 6 0 10z"
      />
      <path [attr.fill]="c['heading']" d="M36 27h48v5H36z" />
      <path [attr.fill]="c['brand']" d="M12 38h30v7H12zM12 60h26v7H12z" />
      <path [attr.fill]="c['ornament']" d="M46 41h62v1H46zM42 63h66v1H42z" />
      <path
        [attr.fill]="c['text']"
        d="M12 49h26v3H12zM12 55h20v2H12zM12 71h24v3H12zM98 49h10v3H98zM98 71h10v3H98z"
      />
    </svg>
  `,
})
export class RusticVintageThumb extends Thumb {}
