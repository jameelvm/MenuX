import { NgComponentOutlet } from '@angular/common';
import { Component, Type, computed, input } from '@angular/core';
import { DesignTemplate } from '../../core/menus';
import { ClassicHeritageThumb } from './design-thumbs/classic-heritage';
import { ContemporaryArabicThumb } from './design-thumbs/contemporary-arabic';
import { DarkEleganceThumb } from './design-thumbs/dark-elegance';
import { GardenFreshThumb } from './design-thumbs/garden-fresh';
import { ModernBistroThumb } from './design-thumbs/modern-bistro';
import { ModernMinimalThumb } from './design-thumbs/modern-minimal';
import { RusticBistroThumb } from './design-thumbs/rustic-bistro';
import { RusticVintageThumb } from './design-thumbs/rustic-vintage';
import { StandardThumb } from './design-thumbs/standard';
import { Thumb } from './design-thumbs/thumb';

type Colors = Readonly<Record<string, string>>;

/** The drawing of each design. One without a drawing gets that of the standard look. */
export const DESIGN_THUMBS: Readonly<Record<string, Type<Thumb>>> = {
  'modern-bistro': ModernBistroThumb,
  'garden-fresh': GardenFreshThumb,
  'rustic-bistro': RusticBistroThumb,
  'classic-heritage': ClassicHeritageThumb,
  'modern-minimal': ModernMinimalThumb,
  'rustic-vintage': RusticVintageThumb,
  'contemporary-arabic': ContemporaryArabicThumb,
  'dark-elegance': DarkEleganceThumb,
};

/** A small drawing of a design in its colours, or of the standard look. */
@Component({
  selector: 'adm-design-thumb',
  imports: [NgComponentOutlet],
  template: `<ng-container *ngComponentOutlet="drawing(); inputs: { colors: colors() }" />`,
})
export class DesignThumb {
  readonly design = input.required<DesignTemplate | null>();
  /** One of the design's palettes; the first when left out. */
  readonly palette = input<string>();

  protected readonly drawing = computed(
    () => DESIGN_THUMBS[this.design()?.template ?? ''] ?? StandardThumb,
  );
  protected readonly colors = computed<Colors>(() => {
    const palettes = this.design()?.palettes ?? [];
    return (palettes.find((p) => p.key === this.palette()) ?? palettes[0])?.colors ?? {};
  });
}

/** What a setting does, drawn: a value without a drawing shows only its name. */
@Component({
  selector: 'adm-option-picture',
  template: `
    @if (known()) {
      <svg class="design-thumb" viewBox="0 0 120 56" aria-hidden="true">
        <path fill="#f4f1ea" d="M0 0h120v56H0z" />
        @switch (name()) {
          @case ('photos.section') {
            <path fill="#4b4f49" d="M10 10h30v5H10zM10 24h40v3H10zM10 33h34v3H10zM10 42h38v3H10z" />
            <rect x="62" y="8" width="48" height="40" rx="5" fill="#cbb9a8" />
            <circle cx="86" cy="28" r="15" fill="#ffffff" />
            <circle cx="86" cy="28" r="10" fill="#d29a2e" />
          }
          @case ('photos.cards') {
            <path fill="#ffffff" d="M8 6h46v44H8zM60 6h24v44H60zM89 6h24v44H89z" />
            <path fill="#cbb9a8" d="M8 6h46v31H8zM60 6h24v26H60zM89 6h24v26H89z" />
            <circle cx="31" cy="21" r="11" fill="#d29a2e" />
            <circle cx="72" cy="19" r="7" fill="#b5532f" />
            <circle cx="101" cy="19" r="7" fill="#7f9160" />
            <path fill="#4b4f49" d="M13 42h24v3H13zM64 37h15v3H64zM93 37h15v3H93z" />
          }
          @case ('photos.mixed') {
            <path fill="#ffffff" d="M8 6h36v44H8z" />
            <path fill="#4b4f49" d="M13 11h20v3H13zM13 18h26v2H13z" />
            <path
              fill="#cbb9a8"
              d="M8 25h36v25H8zM54 6h20v13H54zM54 22h20v13H54zM54 38h20v12H54z"
            />
            <circle cx="26" cy="38" r="9" fill="#d29a2e" />
            <circle cx="64" cy="12.5" r="4.5" fill="#b5532f" />
            <circle cx="64" cy="28.5" r="4.5" fill="#7f9160" />
            <circle cx="64" cy="44" r="4.5" fill="#d29a2e" />
            <path fill="#4b4f49" d="M80 11h24v3H80zM80 27h24v3H80zM80 43h24v3H80z" />
          }
          @case ('photos.beside')
          @case ('photos.small')
          @case ('photos.dishes') {
            @for (y of [6, 22, 38]; track y) {
              <rect x="10" [attr.y]="y" width="14" height="12" rx="2.5" fill="#cbb9a8" />
              <circle cx="17" [attr.cy]="y + 6" r="4" fill="#ffffff" />
              <path
                fill="#4b4f49"
                [attr.d]="'M32 ' + (y + 2) + 'h34v3H32zM100 ' + (y + 2) + 'h10v3h-10z'"
              />
              <path fill="#a9aba3" [attr.d]="'M32 ' + (y + 8) + 'h48v2H32z'" />
            }
          }
          @case ('price.plain') {
            <path fill="#4b4f49" d="M10 17h34v4H10zM10 35h26v4H10zM96 17h14v4H96zM96 35h14v4H96z" />
          }
          @case ('price.dotted') {
            <path fill="#4b4f49" d="M10 17h34v4H10zM10 35h26v4H10zM96 17h14v4H96zM96 35h14v4H96z" />
            <path
              fill="none"
              stroke="#7d8a4e"
              stroke-width="2"
              stroke-dasharray="2 4"
              d="M50 20h42M42 38h50"
            />
          }
          @case ('ornament.circles') {
            <path fill="#a9ba9f" d="M86 0h34v26A30 30 0 0 1 86 0zM0 30a27 27 0 0 1 29 26H0z" />
            <path fill="#4b4f49" d="M36 20h48v6H36zM46 34h28v3H46z" />
          }
          @case ('ornament.countryside') {
            <path
              fill="none"
              stroke="#8a6242"
              d="M0 17c20-9 36-7 52 0s44 6 68-5M8 26l28-6M36 27l11-7M60 27v-7M84 27l-11-7M112 26l-28-6"
            />
            <path
              fill="#8a6242"
              d="M62 11h18v9H62zM60 11l4-5h14l4 5zM51 20c-3-6-2-11 0-16 2 5 3 10 0 16zM92 18c-2-4-2-8 0-12 2 4 2 8 0 12z"
            />
            <path fill="#4b4f49" d="M36 33h48v6H36zM46 45h28v3H46z" />
          }
          @case ('ornament.arch') {
            <path fill="#0d3f45" d="M0 0h120v56H0z" />
            <path
              fill="none"
              stroke="#b78a49"
              d="M4 0l9 9 9-9M0 4l9 9-9 9M13 9l9 9 9-9-9-9M98 0l9 9 9-9M120 4l-9 9 9 9M107 9l-9 9-9-9 9-9"
            />
            <path
              fill="#0d3f45"
              stroke="#b78a49"
              stroke-width="1.5"
              d="M0 30c2-7 8-7 14-8C34 19 50 20 60 5c10 15 26 14 46 17 6 1 12 1 14 8"
            />
            <path fill="#f8f0dc" d="M36 31h48v6H36zM46 44h28v3H46z" />
          }
          @case ('ornament.frame') {
            <path fill="#0f0e0d" d="M0 0h120v56H0z" />
            <path
              fill="none"
              stroke="#c79a4b"
              d="M4.5 13q9 0 9-9h93q0 9 9 9v30q-9 0-9 9h-93q0-9-9-9zM8.5 16q8 0 8-8h87q0 8 8 8v24q-8 0-8 8h-87q0-8-8-8z"
            />
            <path fill="#e0b96f" d="M36 21h48v6H36z" />
            <path fill="#f4ede0" d="M46 34h28v3H46z" />
          }
          @case ('ornament.awning') {
            <path fill="#ffffff" d="M0 0h120v14H0z" />
            <path
              fill="#1d3a2f"
              d="M0 0h12v14a6 6 0 0 1-12 0zM24 0h12v14a6 6 0 0 1-12 0zM48 0h12v14a6 6 0 0 1-12 0zM72 0h12v14a6 6 0 0 1-12 0zM96 0h12v14a6 6 0 0 1-12 0z"
            />
            <path fill="#4b4f49" d="M36 30h48v6H36zM46 43h28v3H46z" />
          }
          @case ('ornament.none') {
            <path fill="#4b4f49" d="M36 20h48v6H36zM46 34h28v3H46z" />
          }
          @default {
            <path fill="#4b4f49" d="M36 20h48v6H36zM46 34h28v3H46z" />
            <path
              fill="none"
              stroke="#7d8a4e"
              stroke-width="1.5"
              d="M4 34C6 18 14 8 30 4M116 22c-2 16-10 26-26 30"
            />
            <path
              fill="#7d8a4e"
              d="M6 28c-4-5-3-10 1-14 3 5 3 10-1 14zM12 17c-2-6 0-10 5-13 2 6 0 10-5 13zM9 25c2-5 6-7 11-7-1 5-5 8-11 7zM18 12c3-4 8-5 12-3-3 4-7 6-12 3zM114 28c4 5 3 10-1 14-3-5-3-10 1-14zM108 39c2 6 0 10-5 13-2-6 0-10 5-13zM111 31c-2 5-6 7-11 7 1-5 5-8 11-7zM102 44c-3 4-8 5-12 3 3-4 7-6 12-3z"
            />
          }
        }
      </svg>
    }
  `,
})
export class OptionPicture {
  readonly option = input.required<string>();
  readonly value = input.required<string>();

  protected readonly name = computed(() => `${this.option()}.${this.value()}`);
  protected readonly known = computed(() => OPTION_PICTURES.includes(this.name()));
}

const OPTION_PICTURES = [
  'photos.section',
  'photos.dishes',
  'price.plain',
  'price.dotted',
  'ornament.none',
  'ornament.olive',
  'ornament.leaves',
  'ornament.circles',
  'ornament.countryside',
  'ornament.arch',
  'ornament.frame',
  'ornament.awning',
  'photos.cards',
  'photos.small',
  'photos.mixed',
  'photos.beside',
];
