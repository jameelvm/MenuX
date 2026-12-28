import {
  DOCUMENT,
  Component,
  ElementRef,
  afterRenderEffect,
  computed,
  inject,
  input,
  signal,
  viewChild,
  viewChildren,
} from '@angular/core';
import { Look } from './design';
import { GuestFiles, Localized, MenuItem, Money, Snapshot } from './guest-files';
import { formatDelta, formatMoney } from './money';
import { Hours } from './schedule';
import { Texts } from './texts';

/**
 * One published menu. The same content has three layouts (styles.scss): a phone gets photo tiles and, once they are
 * scrolled away, a bar with the section buttons; a tablet two dishes per row; a computer a section list at the side.
 */
@Component({
  selector: 'pub-menu',
  templateUrl: './menu-view.html',
})
export class MenuView {
  protected readonly texts = inject(Texts);
  private readonly document = inject(DOCUMENT);
  private readonly files = inject(GuestFiles);
  private readonly look = inject(Look);

  readonly menu = input.required<Snapshot>();
  readonly tenantId = input.required<string>();
  readonly business = input.required<string>();
  /** Null when the menu has no schedule: then nothing is said about opening. */
  readonly hours = input<Hours | null>(null);

  protected readonly query = signal('');
  protected readonly current = signal<string | null>(null);
  /** The tiles have left the screen: the bar with the section buttons takes over. */
  protected readonly scrolled = signal(false);
  /** Photos that couldn't be loaded are left out instead of showing a broken picture. */
  private readonly missing = signal<ReadonlySet<string>>(new Set());

  protected readonly sections = computed(() => this.menu().sections.filter((s) => s.items.length));
  protected readonly tiles = computed(() =>
    this.sections().map((section) => ({
      section,
      photo: this.look.photosOnButtons() ? (this.firstPhoto(section.items)?.photo ?? null) : null,
    })),
  );
  protected readonly hasPhotos = computed(() => this.tiles().some((tile) => tile.photo));

  /** The dishes to show: all, or those whose name or description has every word the guest typed, in any language. */
  protected readonly shown = computed(() => {
    const words = simplify(this.query()).split(/\s+/).filter(Boolean);
    if (!words.length) {
      return this.sections();
    }
    const matches = (item: MenuItem) => {
      const text = simplify([...wordsOf(item.name), ...wordsOf(item.description)].join(' '));
      return words.every((word) => text.includes(word));
    };
    return this.sections()
      .map((section) => ({ ...section, items: section.items.filter(matches) }))
      .filter((section) => section.items.length);
  });

  private readonly searchField = viewChild.required<ElementRef<HTMLInputElement>>('searchField');
  private readonly intro = viewChild.required<ElementRef<HTMLElement>>('intro');
  private readonly chips = viewChild<ElementRef<HTMLElement>>('chips');
  private readonly blocks = viewChildren<ElementRef<HTMLElement>>('block');

  constructor() {
    afterRenderEffect((onCleanup) => {
      const blocks = this.blocks();
      const intro = this.intro().nativeElement;
      if (typeof IntersectionObserver === 'undefined') {
        return;
      }
      // The section that crosses a line near the top of the screen is the current one.
      const reading = new IntersectionObserver(
        (entries) => {
          const entry = entries.find((e) => e.isIntersecting);
          if (entry) {
            this.markCurrent((entry.target as HTMLElement).dataset['section']!);
          }
        },
        // Named, because in the preview's frame it would otherwise be the admin page around it.
        { root: this.document, rootMargin: '-140px 0px -75% 0px' },
      );
      blocks.forEach((block) => reading.observe(block.nativeElement));
      const leaving = new IntersectionObserver(
        ([entry]) =>
          this.scrolled.set(!entry.isIntersecting && entry.boundingClientRect.bottom <= 0),
        { root: this.document },
      );
      leaving.observe(intro);
      onCleanup(() => {
        reading.disconnect();
        leaving.disconnect();
      });
    });
  }

  /**
   * An item with sizes has no price of its own: each size shows its price, also in an old version that still has a menu
   * price for the item (D7-8).
   */
  protected price(item: MenuItem): string {
    return item.price && !item.variants.length ? this.money(item.price) : '';
  }

  protected allergens(item: MenuItem): string {
    return this.texts.list((item.allergens ?? []).map((code) => this.texts.code('allergen', code)));
  }

  protected money(money: Money): string {
    return formatMoney(money, this.texts.arabic());
  }

  protected delta(money: Money): string {
    return formatDelta(money, this.texts.arabic());
  }

  protected dishPhoto(item: MenuItem, section: number) {
    return this.oneLarge(section) ? null : this.photo(item);
  }

  /** How wide a dish's photo stands, so that the browser loads a sharp one but not a needlessly large one. */
  protected photoSizes(first: boolean): string {
    if (this.look.photos() === 'mixed') {
      return '(min-width: 44rem) 232px, 124px';
    }
    if (this.look.photos() !== 'cards') {
      return '160px';
    }
    return first
      ? '(min-width: 75rem) 580px, 100vw'
      : '(min-width: 64rem) 280px, (min-width: 44rem) 32vw, 50vw';
  }

  /** The large photo of a section, for a design with one photo per section: its first dish that has one. */
  protected sectionPhoto(items: readonly MenuItem[], section: number) {
    return this.oneLarge(section) ? this.firstPhoto(items) : null;
  }

  /** `mixed`: the first section shown, the third and so on have one large photo, the others one at each dish. */
  private oneLarge(section: number): boolean {
    const photos = this.look.photos();
    return photos === 'section' || (photos === 'mixed' && section % 2 === 0);
  }

  private firstPhoto(items: readonly MenuItem[]) {
    for (const item of items) {
      const photo = this.photo(item);
      if (photo) {
        return { item, photo };
      }
    }
    return null;
  }

  private photo(item: MenuItem) {
    const photo =
      this.look.photos() !== 'none' ? this.files.photo(this.tenantId(), item.image) : null;
    return photo && !this.missing().has(photo.assetId) ? photo : null;
  }

  protected hidePhoto(assetId: string): void {
    this.missing.update((all) => new Set(all).add(assetId));
  }

  protected search(event: Event): void {
    this.query.set((event.target as HTMLInputElement).value);
  }

  protected toSearch(): void {
    this.searchField().nativeElement.focus();
  }

  protected toTop(): void {
    this.document.defaultView?.scrollTo(0, 0);
  }

  /** Links with `#…` would leave the page, because addresses resolve against the site's root. */
  protected goTo(sectionId: string): void {
    const heading = this.document.getElementById(`section-${sectionId}`);
    heading?.scrollIntoView();
    heading?.focus({ preventScroll: true });
  }

  protected isCurrent(sectionId: string): boolean {
    return (this.current() ?? this.sections()[0]?.id) === sectionId;
  }

  private markCurrent(sectionId: string): void {
    this.current.set(sectionId);
    const chips = this.chips()?.nativeElement;
    const chip = chips?.querySelector(`[data-chip="${sectionId}"]`);
    if (chips && chip) {
      const from = chips.getBoundingClientRect();
      const to = chip.getBoundingClientRect();
      const distance = to.x + to.width / 2 - (from.x + from.width / 2);
      chips.scrollBy({ left: distance }); // rtl-ok: a distance on screen, the same in both directions
    }
  }
}

const wordsOf = (text: Localized) => Object.values(text ?? {});

/** Without capitals, accents and Arabic vowel marks, so "creme" finds "Crème". */
function simplify(text: string): string {
  return text.normalize('NFKD').replace(/\p{M}/gu, '').toLowerCase();
}
