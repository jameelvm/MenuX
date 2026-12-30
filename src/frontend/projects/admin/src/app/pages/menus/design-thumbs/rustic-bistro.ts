import { Component } from '@angular/core';
import { Thumb } from './thumb';

@Component({
  selector: 'adm-rustic-bistro-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      @let c = colors();
      <path [attr.fill]="c['background']" d="M0 0h120v84H0z" />
      <path fill="#cbb9a8" d="M0 0h50v24H0z" />
      <circle cx="24" cy="11" r="8.5" fill="#b5532f" />
      <path [attr.fill]="c['heading']" d="M62 8h42v5H62zM70 17h26v2H70z" />
      <rect x="6" y="29" width="38" height="50" rx="2" [attr.fill]="c['header']" />
      <path [attr.fill]="c['onDark']" d="M11 34h18v4H11zM11 42h26v2H11zM11 47h26v2H11z" />
      <path fill="#cbb9a8" d="M6 54h38v25H6z" />
      <circle cx="25" cy="67" r="9" fill="#d29a2e" />
      <path [attr.fill]="c['heading']" d="M52 32h22v4H52z" />
      <path [attr.stroke]="c['ornament']" d="M79 34h34" />
      <path fill="#cbb9a8" d="M52 41h22v17H52zM52 62h22v17H52z" />
      <circle cx="63" cy="49.5" r="6" fill="#7f9160" />
      <circle cx="63" cy="70.5" r="6" fill="#b5532f" />
      <path
        [attr.fill]="c['text']"
        d="M79 44h19v3H79zM106 44h7v3h-7zM79 50h24v2H79zM79 65h19v3H79zM106 65h7v3h-7zM79 71h24v2H79z"
      />
    </svg>
  `,
})
export class RusticBistroThumb extends Thumb {}
