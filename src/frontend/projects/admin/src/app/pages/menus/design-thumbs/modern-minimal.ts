import { Component } from '@angular/core';
import { Thumb } from './thumb';

@Component({
  selector: 'adm-modern-minimal-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      @let c = colors();
      <path [attr.fill]="c['background']" d="M0 0h120v84H0z" />
      <path
        [attr.fill]="c['ornament']"
        d="M88 0h32v26A28 28 0 0 1 88 0zM0 60a24 24 0 0 1 26 24H0z"
      />
      <path
        [attr.fill]="c['heading']"
        d="M38 13h44v4H38zM50 21h20v2H50zM20 34h22v3H20zM20 41h80v1H20z"
      />
      <path
        [attr.fill]="c['text']"
        d="M20 48h22v3H20zM92 48h8v3h-8zM20 60h27v3H20zM92 60h8v3h-8zM36 72h20v3H36zM92 72h8v3h-8z"
      />
      <path [attr.fill]="c['line']" d="M20 54h40v2H20zM20 66h36v2H20z" />
    </svg>
  `,
})
export class ModernMinimalThumb extends Thumb {}
