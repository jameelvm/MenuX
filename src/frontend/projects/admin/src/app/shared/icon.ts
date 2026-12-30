import { Component, computed, input } from '@angular/core';

/** Line drawings on a 24 × 24 grid. A page has the same icon in the navigation and on the home page. */
const ICONS = {
  home: ['M4 11l8-7 8 7', 'M6 9.5V20h12V9.5', 'M10 20v-6h4v6'],
  menus: ['M5 4h11a3 3 0 0 1 3 3v13H8a3 3 0 0 1-3-3z', 'M9 9h6', 'M9 13h6'],
  catalog: ['M4 4h7v7H4z', 'M13 4h7v7h-7z', 'M4 13h7v7H4z', 'M13 13h7v7h-7z'],
  modifierGroups: ['M4 7h10', 'M18 7h2', 'M4 17h2', 'M10 17h10', 'M16 5v4', 'M8 15v4'],
  locations: [
    'M12 21s-7-6.1-7-11a7 7 0 0 1 14 0c0 4.9-7 11-7 11z',
    'M12 12.5a2.5 2.5 0 1 0 0-5 2.5 2.5 0 0 0 0 5z',
  ],
  staff: [
    'M9 11a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7z',
    'M2.5 20v-1a5 5 0 0 1 5-5h3a5 5 0 0 1 5 5v1',
    'M16 4.3a3.5 3.5 0 0 1 0 6.4',
    'M18.5 14.4a5 5 0 0 1 3 4.6v1',
  ],
  shield: ['M12 3l7 3v5c0 4.5-3 8-7 10-4-2-7-5.5-7-10V6z', 'M9 12l2 2 4-4'],
  businesses: [
    'M4 11v9h16v-9',
    'M5 4h14l2 6a3 3 0 0 1-6 0 3 3 0 0 1-6 0 3 3 0 0 1-6 0z',
    'M10 20v-5h4v5',
  ],
  deletions: ['M4 7h16', 'M9 7V4h6v3', 'M6 7l1 13h10l1-13', 'M10 11v5', 'M14 11v5'],
  cleanup: ['M4 12a8 8 0 1 0 2.3-5.6L4 8.5', 'M4 4v4.5h4.5', 'M12 8v4l3 2'],
  menu: ['M4 7h16', 'M4 12h16', 'M4 17h16'],
  back: ['M20 12H5', 'M11 6l-6 6 6 6'],
  schedule: ['M12 20a8 8 0 1 0 0-16 8 8 0 0 0 0 16z', 'M12 8v4l3 2'],
  details: ['M4 20l1-4L16 5l3 3L8 19z', 'M14 7l3 3'],
  templates: ['M4 5h16v14H4z', 'M4 10h16', 'M10 10v9'],
  style: [
    'M4 8h8',
    'M16 8h4',
    'M14 6a2 2 0 1 0 0 4 2 2 0 0 0 0-4z',
    'M4 16h3',
    'M11 16h9',
    'M9 14a2 2 0 1 0 0 4 2 2 0 0 0 0-4z',
  ],
  design: [
    'M12 4a8 8 0 1 0 0 16c1.5 0 2-1 1.5-2-.6-1.3.3-2.5 1.7-2.5H17a3.5 3.5 0 0 0 3.5-3.5C20.5 7.5 16.7 4 12 4z',
    'M8 11h.01',
    'M12 8h.01',
    'M16 11h.01',
  ],
  fonts: [
    'M3 18l5-12 5 12',
    'M4.8 14h6.4',
    'M20.5 11v7',
    'M20.5 14.5a3 3 0 1 1-6 0 3 3 0 0 1 6 0z',
  ],
  photos: ['M4 5h16v14H4z', 'M4 16l4.5-4.5L13 16l3-3 4 4', 'M15.5 9.5h.01'],
  ornament: ['M5 19C5 10 10 5 19 5c0 9-5 14-14 14z', 'M5 19l8-8'],
  price: ['M4 4h8l8 8-8 8-8-8z', 'M8.5 8.5h.01'],
  history: ['M4 12a8 8 0 1 0 2.5-5.8L4 8.5', 'M4 4v4.5h4.5', 'M12 8v4l3 2'],
  switch: ['M4 8h15', 'M15 4l4 4-4 4', 'M20 16H5', 'M9 12l-4 4 4 4'],
  signOut: ['M10 4H5v16h5', 'M10 12h10', 'M16 8l4 4-4 4'],
} as const;

export type IconName = keyof typeof ICONS;

/** Decoration next to a text, so it is hidden from screen readers. */
@Component({
  selector: 'adm-icon',
  host: { class: 'icon-host', 'aria-hidden': 'true' },
  template: `
    <svg
      class="icon"
      [class.icon-directional]="name() === 'signOut' || name() === 'back'"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      stroke-width="1.8"
      stroke-linecap="round"
      stroke-linejoin="round"
    >
      @for (d of paths(); track $index) {
        <path [attr.d]="d" />
      }
    </svg>
  `,
})
export class Icon {
  readonly name = input.required<IconName>();
  protected readonly paths = computed(() => ICONS[this.name()]);
}
