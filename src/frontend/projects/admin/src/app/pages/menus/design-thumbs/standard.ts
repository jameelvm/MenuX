import { Component } from '@angular/core';
import { Thumb } from './thumb';

@Component({
  selector: 'adm-standard-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      <path fill="#fbf9f6" d="M0 0h120v84H0z" />
      <path fill="#0d0a0a" d="M0 0h120v28H0z" />
      <path fill="#cbb9a8" d="M78 0h42v28H78z" />
      <circle cx="15" cy="14" r="6" fill="#f6bd62" />
      <path fill="#ffffff" d="M26 9h34v5H26zM26 17h20v2H26z" />
      <path
        fill="#e6dfd8"
        d="M8 34h23v13H8zM35 34h23v13H35zM62 34h23v13H62zM89 34h23v13H89zM8 53h16v12H8zM8 69h16v12H8zM64 53h16v12H64zM64 69h16v12H64z"
      />
      <path fill="#6b0a18" d="M28 54h24v3H28zM28 70h20v3H28zM84 54h22v3H84zM84 70h24v3H84z" />
      <path fill="#d0c6bd" d="M28 60h28v2H28zM28 76h26v2H28zM84 60h26v2H84zM84 76h22v2H84z" />
    </svg>
  `,
})
export class StandardThumb extends Thumb {}
