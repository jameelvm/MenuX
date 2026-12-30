import { Component } from '@angular/core';
import { Thumb } from './thumb';

@Component({
  selector: 'adm-garden-fresh-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      @let c = colors();
      <path [attr.fill]="c['background']" d="M0 0h120v84H0z" />
      <path [attr.fill]="c['header']" d="M0 0h120v20H0z" />
      <path
        fill="#7f9160"
        d="M0 20c0-9 4-13 13-14-1 8-5 13-13 14zM120 20c0-9-4-13-13-14 1 8 5 13 13 14z"
      />
      <path [attr.fill]="c['onDark']" d="M36 6h48v5H36z" />
      <path
        [attr.fill]="c['ornament']"
        d="M46 15c9-2 19-2 28-1-9 1-19 2-28 1zM32 30c6-1 11-1 16 0-5 1-11 1-16 0z"
      />
      <path [attr.fill]="c['heading']" d="M8 27h21v5H8z" />
      <path
        [attr.fill]="c['text']"
        d="M8 36h30v2H8zM8 41h24v2H8zM8 46h28v2H8zM56 36h7v2h-7zM56 41h7v2h-7zM56 46h7v2h-7z"
      />
      <rect x="72" y="25" width="40" height="24" rx="4" fill="#cbb9a8" />
      <circle cx="92" cy="37" r="9" fill="#ffffff" />
      <circle cx="92" cy="37" r="6" [attr.fill]="c['ornament']" />
      <rect x="4" y="54" width="112" height="30" rx="5" [attr.fill]="c['panel']" />
      <rect x="8" y="58" width="38" height="23" rx="4" fill="#cbb9a8" />
      <circle cx="27" cy="69.5" r="8" fill="#ffffff" />
      <circle cx="27" cy="69.5" r="5" fill="#b5532f" />
      <path
        [attr.fill]="c['onDark']"
        d="M54 60h24v5H54zM54 69h32v2H54zM54 75h26v2H54zM102 69h7v2h-7zM102 75h7v2h-7z"
      />
    </svg>
  `,
})
export class GardenFreshThumb extends Thumb {}
