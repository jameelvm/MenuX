import { Component } from '@angular/core';
import { Thumb } from './thumb';

@Component({
  selector: 'adm-dark-elegance-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      @let c = colors();
      <path [attr.fill]="c['background']" d="M0 0h120v84H0z" />
      <path
        fill="none"
        [attr.stroke]="c['ornament']"
        d="M4.5 12q7 0 7-7h97q0 7 7 7v60q-7 0-7 7h-97q0-7-7-7z"
      />
      <path
        [attr.fill]="c['ornament']"
        d="M60 9c2 3 2 5 0 8-2-3-2-5 0-8zM54 12c3 1 4 2 5 5-3 0-5-2-5-5zM66 12c-3 1-4 2-5 5 3 0 5-2 5-5zM16 37h26v1H16zM78 37h26v1H78z"
      />
      <path [attr.fill]="c['heading']" d="M36 22h48v5H36zM48 35h24v4H48z" />
      <path
        [attr.fill]="c['text']"
        d="M16 46h26v3H16zM16 56h20v3H16zM16 66h24v3H16zM66 46h20v3H66zM66 56h24v3H66zM66 66h16v3H66z"
      />
      <path
        [attr.fill]="c['heading']"
        d="M48 46h7v3h-7zM48 56h7v3h-7zM48 66h7v3h-7zM97 46h7v3h-7zM97 56h7v3h-7zM97 66h7v3h-7z"
      />
    </svg>
  `,
})
export class DarkEleganceThumb extends Thumb {}
