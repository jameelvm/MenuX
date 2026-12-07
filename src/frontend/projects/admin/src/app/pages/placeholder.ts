import { Component, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { TranslatePipe } from '../core/i18n';

/** Navigation target for screens built in the next week-4 slices. */
@Component({
  selector: 'adm-placeholder',
  imports: [TranslatePipe, RouterLink],
  template: `
    <div class="page-header">
      <div class="page-header-text">
        <h1>{{ titleKey() | t }}</h1>
      </div>
    </div>
    <section class="empty-state">
      <span class="tile-icon" aria-hidden="true">
        <svg
          class="icon"
          viewBox="0 0 24 24"
          fill="none"
          stroke="currentColor"
          stroke-width="1.8"
          stroke-linecap="round"
          stroke-linejoin="round"
        >
          <path
            d="M14.7 6.3a4 4 0 0 0-5.4 5.4L4 17v3h3l5.3-5.3a4 4 0 0 0 5.4-5.4l-2.5 2.5-2.4-.6-.6-2.4z"
          />
        </svg>
      </span>
      <h2>{{ titleKey() | t }}</h2>
      <p>{{ 'placeholder.lead' | t }}</p>
      <a class="btn btn-small" routerLink="/home">{{ 'placeholder.back' | t }}</a>
    </section>
  `,
})
export class Placeholder {
  /** From the route's data (component input binding). */
  readonly titleKey = input('nav.home');
}
