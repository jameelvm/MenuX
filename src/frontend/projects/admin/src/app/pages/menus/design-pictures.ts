import { Component, computed, input } from '@angular/core';
import { DesignTemplate } from '../../core/menus';

type Colors = Readonly<Record<string, string>>;

/** A small drawing of a design in its colours, or of the standard look: the gallery and the colour choices use it. */
@Component({
  selector: 'adm-design-thumb',
  template: `
    <svg class="design-thumb" viewBox="0 0 120 84" aria-hidden="true">
      @let c = colors();
      @if (!design()) {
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
      } @else if (design()!.kind === 'classic') {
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
      } @else {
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
      }
    </svg>
  `,
})
export class DesignThumb {
  readonly design = input.required<DesignTemplate | null>();
  /** One of the design's palettes; the first when left out. */
  readonly palette = input<string>();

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
];
