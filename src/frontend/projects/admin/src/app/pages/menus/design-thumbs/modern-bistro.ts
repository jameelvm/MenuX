import { Component } from '@angular/core';
import { Thumb } from './thumb';

@Component({
  selector: 'adm-modern-bistro-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      @let c = colors();
      <path [attr.fill]="c['background']" d="M0 0h120v84H0z" />
      <path fill="#cbb9a8" d="M0 0h120v32H0z" />
      <circle cx="60" cy="18" r="11" fill="#ffffff" />
      <circle cx="60" cy="18" r="7.5" fill="#b5532f" />
      <path [attr.fill]="c['surface']" d="M0 0h120v7H0z" />
      <path
        [attr.fill]="c['header']"
        d="M0 0h10v7a5 5 0 0 1-10 0zM20 0h10v7a5 5 0 0 1-10 0zM40 0h10v7a5 5 0 0 1-10 0zM60 0h10v7a5 5 0 0 1-10 0zM80 0h10v7a5 5 0 0 1-10 0zM100 0h10v7a5 5 0 0 1-10 0z"
      />
      <rect x="28" y="25" width="64" height="15" rx="2" [attr.fill]="c['header']" />
      <path [attr.fill]="c['onDark']" d="M40 30h40v4H40z" />
      <path [attr.fill]="c['surface']" d="M8 46h48v36H8zM62 46h23v36H62zM89 46h23v36H89z" />
      <path fill="#cbb9a8" d="M8 46h48v24H8zM62 46h23v20H62zM89 46h23v20H89z" />
      <circle cx="32" cy="58" r="9" [attr.fill]="c['ornament']" />
      <circle cx="73.5" cy="56" r="6" fill="#b5532f" />
      <circle cx="100.5" cy="56" r="6" fill="#7f9160" />
      <path
        [attr.fill]="c['text']"
        d="M12 74h24v3H12zM65 70h15v3H65zM65 75h8v2h-8zM92 70h15v3H92zM92 75h8v2h-8z"
      />
    </svg>
  `,
})
export class ModernBistroThumb extends Thumb {}
