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
      } @else if (design()!.template === 'modern-minimal') {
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
      } @else if (design()!.template === 'rustic-vintage') {
        <path [attr.fill]="c['background']" d="M0 0h120v84H0z" />
        <path
          fill="none"
          [attr.stroke]="c['ornament']"
          d="M0 13c18-9 34-7 50 0s46 6 70-4M8 22l26-6M34 23l12-7M60 23v-7M86 23l-12-7M112 22l-26-6M0 82c30-9 80-9 120 0"
        />
        <path
          [attr.fill]="c['ornament']"
          d="M62 8h16v8H62zM60 8l4-4h12l4 4zM52 16c-3-5-2-9 0-13 2 4 3 8 0 13zM90 15c-2-4-2-7 0-10 2 3 2 6 0 10z"
        />
        <path [attr.fill]="c['heading']" d="M36 27h48v5H36z" />
        <path [attr.fill]="c['brand']" d="M12 38h30v7H12zM12 60h26v7H12z" />
        <path [attr.fill]="c['ornament']" d="M46 41h62v1H46zM42 63h66v1H42z" />
        <path
          [attr.fill]="c['text']"
          d="M12 49h26v3H12zM12 55h20v2H12zM12 71h24v3H12zM98 49h10v3H98zM98 71h10v3H98z"
        />
      } @else if (design()!.template === 'contemporary-arabic') {
        <path [attr.fill]="c['header']" d="M0 0h120v84H0z" />
        <path
          fill="none"
          [attr.stroke]="c['ornament']"
          stroke-width=".7"
          d="M4 0l8 8 8-8M0 4l8 8-8 8M12 8l8 8 8-8-8-8M100 0l8 8 8-8M120 4l-8 8 8 8M108 8l-8 8-8-8 8-8"
        />
        <path
          [attr.fill]="c['header']"
          [attr.stroke]="c['ornament']"
          d="M0 24c2-6 8-6 14-7C34 15 50 16 60 4c10 12 26 11 46 13 6 1 12 1 14 7"
        />
        <path [attr.fill]="c['onDark']" d="M38 19h44v5H38z" />
        <path
          [attr.fill]="c['background']"
          [attr.stroke]="c['ornament']"
          d="M5 37q0-7 7-7h96q7 0 7 7v33c-2 6-8 5-12 6-20 2-34 0-43 7-9-7-23-5-43-7-4-1-10 0-12-6z"
        />
        <path fill="none" [attr.stroke]="c['ornament']" d="M42 35h36l4 4-4 4H42l-4-4z" />
        <path [attr.fill]="c['heading']" d="M48 37.5h24v3H48z" />
        <path
          [attr.fill]="c['text']"
          d="M14 49h26v3H14zM14 57h20v3H14zM14 65h24v3H14zM98 49h8v3h-8zM98 57h8v3h-8zM98 65h8v3h-8z"
        />
      } @else if (design()!.template === 'dark-elegance') {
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
      } @else if (design()!.template === 'modern-bistro') {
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
      } @else if (design()!.template === 'rustic-bistro') {
        <path [attr.fill]="c['background']" d="M0 0h120v84H0z" />
        <path fill="#cbb9a8" d="M0 0h50v24H0z" />
        <circle cx="24" cy="11" r="8.5" fill="#b5532f" />
        <path [attr.fill]="c['heading']" d="M62 8h42v5H62zM70 17h26v2H70z" />
        <rect x="6" y="29" width="38" height="50" rx="2" [attr.fill]="c['header']" />
        <path [attr.fill]="c['onDark']" d="M11 34h18v4H11zM11 42h26v2H11zM11 47h26v2H11z" />
        <path fill="#cbb9a8" d="M6 54h38v25H6z" />
        <circle cx="25" cy="67" r="9" fill="#d29a2e" />
        <path [attr.fill]="c['heading']" d="M52 32h22v4H52z" />
        <path [attr.stroke]="c['ornament']" d="M79 34h34" />
        <path fill="#cbb9a8" d="M52 41h22v17H52zM52 62h22v17H52z" />
        <circle cx="63" cy="49.5" r="6" fill="#7f9160" />
        <circle cx="63" cy="70.5" r="6" fill="#b5532f" />
        <path
          [attr.fill]="c['text']"
          d="M79 44h19v3H79zM106 44h7v3h-7zM79 50h24v2H79zM79 65h19v3H79zM106 65h7v3h-7zM79 71h24v2H79z"
        />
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
