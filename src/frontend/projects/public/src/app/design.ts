import { DOCUMENT, Injectable, computed, inject, signal } from '@angular/core';

/**
 * The design in a published menu (doc 06 §6.1; doc 13 §1l): approved names and final colours, checked by the backend.
 * Its stylesheet `design-{template}-{version}.css` is its own file (angular.json), so a guest loads only the one in use.
 */
export interface Design {
  readonly template: string;
  readonly version: number;
  /** `classic`: led by typography, food photos aren't shown. */
  readonly kind: string;
  readonly options: Readonly<Record<string, string>>;
  readonly colors: Readonly<Record<string, string>>;
  /**
   * The approved font combination, with a stylesheet `type-{key}-{version}.css` of its own; `own` are the fonts of the
   * design's stylesheet. Without one (menus from before combinations existed), a menu has these too.
   */
  readonly typography?: { readonly key: string; readonly version: number; readonly own: boolean };
}

/** Colours a design may set; the names on the left are the backend's (`MenuDesigns.cs`). */
const COLORS: Readonly<Record<string, string>> = {
  background: '--background',
  surface: '--surface',
  line: '--line',
  text: '--text',
  muted: '--muted',
  brand: '--brand',
  heading: '--brand-text',
  extra: '--extra',
  note: '--note',
  ornament: '--ornament',
  header: '--header',
  panel: '--panel',
  onDark: '--on-dark',
};

/**
 * Where food photos stand: `all` is the standard look (header, section buttons and small ones at the dishes), `cards` the
 * same with large ones at the dishes. `mixed` has one in the header, and its sections take turns: one large photo for the
 * section, then one at each dish; `beside` has one in the header and one at each dish.
 */
export type Photos = 'all' | 'cards' | 'mixed' | 'beside' | 'section' | 'dishes' | 'none';

/** What a design may offer as its option `photos`. */
const CHOICES: readonly string[] = ['cards', 'mixed', 'beside', 'section', 'dishes'];

/** The menu is shown in the standard look when the stylesheet takes longer than this. */
const TIMEOUT_MS = 4_000;

/**
 * Applies a menu's design to the page, or the standard look. A design this app doesn't know, or whose stylesheet can't be
 * loaded, never keeps the menu from the guest. Colours are set as CSS variables from script, which the strict
 * Content-Security-Policy allows (it forbids style tags and `style="…"` in HTML).
 */
@Injectable({ providedIn: 'root' })
export class Look {
  private readonly document = inject(DOCUMENT);
  private readonly sheets = new Map<string, Promise<boolean>>();
  private readonly current = signal<Design | null>(null);
  private wanted: Design | null = null;

  /** `classic` shows none; other designs may offer the option `photos`. */
  readonly photos = computed<Photos>(() => {
    const design = this.current();
    if (design?.kind === 'classic') {
      return 'none';
    }
    const chosen = design?.options['photos'];
    return chosen && CHOICES.includes(chosen) ? (chosen as Photos) : 'all';
  });
  /** Photos also on the section buttons. */
  readonly photosOnButtons = computed(() => this.photos() === 'all' || this.photos() === 'cards');
  readonly photoInHeader = computed(
    () => this.photosOnButtons() || this.photos() === 'mixed' || this.photos() === 'beside',
  );

  async use(design: Design | null | undefined): Promise<void> {
    this.wanted = design ?? null;
    const fonts = design?.typography?.own === false ? design.typography : null;
    const [usable, typography] = await Promise.all([
      !!design && this.load(`design-${design.template}-${design.version}`),
      !!fonts && this.load(`type-${fonts.key}-${fonts.version}`),
    ]);
    if (this.wanted === (design ?? null)) {
      this.apply(usable ? design! : null, typography ? `${fonts!.key}-${fonts!.version}` : null);
    }
  }

  /** Without `typography`, or if its stylesheet couldn't be loaded, the design's own fonts stay. */
  private apply(design: Design | null, typography: string | null): void {
    const { dataset, style } = this.document.documentElement;
    for (const key of Object.keys(dataset).filter((name) => name.startsWith('design'))) {
      delete dataset[key];
    }
    for (const [name, variable] of Object.entries(COLORS)) {
      const color = design?.colors[name];
      if (color && /^#[0-9a-f]{6}$/.test(color)) {
        style.setProperty(variable, color);
      } else {
        style.removeProperty(variable);
      }
    }
    delete dataset['typography'];
    if (design) {
      if (typography) {
        dataset['typography'] = typography;
      }
      dataset['design'] = design.template;
      for (const [name, value] of Object.entries(design.options)) {
        dataset[`design${name[0].toUpperCase()}${name.slice(1)}`] = value;
      }
    }
    this.current.set(design);
  }

  /** True once the stylesheet is there. A failed one is asked for again next time. */
  private load(name: string): Promise<boolean> {
    if (!/^[a-z-]+-\d+$/.test(name)) {
      return Promise.resolve(false);
    }
    let sheet = this.sheets.get(name);
    if (!sheet) {
      const link = this.document.createElement('link');
      link.rel = 'stylesheet';
      link.href = `${name}.css`;
      sheet = new Promise<boolean>((resolve) => {
        const done = (loaded: boolean) => {
          clearTimeout(timer);
          if (!loaded) {
            this.sheets.delete(name);
            link.remove();
          }
          resolve(loaded);
        };
        const timer = setTimeout(done, TIMEOUT_MS, false);
        link.onload = () => done(true);
        link.onerror = () => done(false);
      });
      this.sheets.set(name, sheet);
      this.document.head.append(link);
    }
    return sheet;
  }
}
