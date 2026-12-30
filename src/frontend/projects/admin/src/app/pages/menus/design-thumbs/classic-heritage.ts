import { Component } from '@angular/core';
import { Thumb } from './thumb';

@Component({
  selector: 'adm-classic-heritage-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      @let c = colors();
      <path [attr.fill]="c['background']" d="M0 0h120v84H0z" />
      <path fill="none" stroke="#a8874f" d="M4.5 4.5h111v75h-111zM7.5 7.5h105v69h-105z" />
      <path [attr.fill]="c['ornament']" d="M10 26c1-9 6-14 15-16-1 8-6 14-15 16z" />
      <path [attr.fill]="c['ornament']" d="M110 58c-1 9-6 14-15 16 1-8 6-14 15-16z" />
      <path [attr.fill]="c['heading']" d="M36 14h48v6H36zM50 33h20v4H50z" />
      <path [attr.fill]="c['ornament']" d="M46 25h28v1H46zM14 35h30v1H14zM76 35h30v1H76z" />
      <path
        [attr.fill]="c['text']"
        d="M14 44h24v3H14zM14 55h20v3H14zM14 66h26v3H14zM66 44h22v3H66zM66 55h25v3H66zM66 66h16v3H66z"
      />
      <path
        [attr.fill]="c['heading']"
        d="M46 44h8v3h-8zM46 55h8v3h-8zM46 66h8v3h-8zM98 44h8v3h-8zM98 55h8v3h-8z"
      />
    </svg>
  `,
})
export class ClassicHeritageThumb extends Thumb {}
