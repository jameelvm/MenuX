import {
  Component,
  ElementRef,
  computed,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { TranslatePipe } from '../core/i18n';

/** One choice. `label` is what the field shows and what search matches; `detail` is secondary text. */
export interface ComboOption {
  readonly value: string;
  readonly label: string;
  readonly detail?: string;
  /** Extra text that search also matches (not shown). */
  readonly keywords?: string;
}

/** A group of options with a heading (dictionary key); groups with no options are not shown. */
export interface ComboGroup {
  readonly labelKey: string;
  readonly options: readonly ComboOption[];
}

/** Lower-case words, treating `_`, `/`, `-` and spaces alike ("new york" matches "America/New_York"). */
export function searchWords(text: string): string[] {
  return text
    .toLocaleLowerCase()
    .split(/[\s_/\-()+:.,]+/)
    .filter((w) => w !== '');
}

/**
 * Options whose label, detail or keywords contain every word of the query (each as a prefix of some word
 * or anywhere in the joined text). An option already listed in an earlier group is not repeated.
 */
export function filterGroups(groups: readonly ComboGroup[], query: string): ComboGroup[] {
  const words = searchWords(query);
  const seen = new Set<string>();
  return groups
    .map((group) => ({
      labelKey: group.labelKey,
      options: group.options.filter((option) => {
        if (seen.has(option.value)) {
          return false;
        }
        const haystack = searchWords(
          `${option.label} ${option.detail ?? ''} ${option.keywords ?? ''}`,
        ).join(' ');
        const match = words.every((w) => haystack.includes(w));
        if (match) {
          seen.add(option.value);
        }
        return match;
      }),
    }))
    .filter((group) => group.options.length > 0);
}

let nextId = 0;

/**
 * Searchable single-choice field (ARIA 1.2 combobox with a list box). The panel has a fixed height and
 * scrolls inside; only values from the options can be chosen. Keyboard: Down/Up move (Down also opens),
 * Home/End, Enter chooses, Escape closes and restores the chosen value, Tab leaves. It opens on click,
 * typing or Down, not on focus, so tabbing through a form doesn't pop it open.
 */
@Component({
  selector: 'adm-combobox',
  imports: [TranslatePipe],
  template: `
    <div class="combo" [class.combo-open]="open()">
      <input
        #field
        role="combobox"
        [id]="inputId()"
        [attr.dir]="dir()"
        autocomplete="off"
        spellcheck="false"
        aria-autocomplete="list"
        [attr.aria-expanded]="open()"
        [attr.aria-controls]="listId"
        [attr.aria-activedescendant]="open() && activeIndex() >= 0 ? optionId(activeIndex()) : null"
        [attr.aria-invalid]="invalid() ? 'true' : null"
        [attr.aria-describedby]="describedBy() || null"
        [value]="open() ? query() : selectedLabel()"
        [placeholder]="placeholder()"
        (click)="show()"
        (input)="onInput($event)"
        (keydown)="onKey($event)"
        (blur)="close()"
      />
      <svg
        class="icon combo-chevron"
        viewBox="0 0 24 24"
        fill="none"
        stroke="currentColor"
        stroke-width="2"
        aria-hidden="true"
      >
        <path d="M6 9l6 6 6-6" />
      </svg>
      @if (open()) {
        <div class="combo-panel" (mousedown)="$event.preventDefault()">
          <ul class="combo-list" role="listbox" [id]="listId" #list [attr.aria-label]="ariaLabel()">
            @for (group of shown(); track group.labelKey) {
              <li role="presentation" class="combo-group">{{ group.labelKey | t }}</li>
              @for (option of group.options; track option.value) {
                @let index = indexOf(option);
                <li
                  role="option"
                  class="combo-option"
                  [id]="optionId(index)"
                  [attr.aria-selected]="option.value === value()"
                  [class.combo-active]="index === activeIndex()"
                  (mousedown)="$event.preventDefault()"
                  (click)="choose(option)"
                  (mousemove)="activeIndex.set(index)"
                >
                  <span class="combo-label" [attr.dir]="dir()">{{ option.label }}</span>
                  @if (option.detail) {
                    <span class="combo-detail" dir="ltr">{{ option.detail }}</span>
                  }
                  @if (option.value === value()) {
                    <svg
                      class="icon combo-check"
                      viewBox="0 0 24 24"
                      fill="none"
                      stroke="currentColor"
                      stroke-width="2.4"
                      aria-hidden="true"
                    >
                      <path d="M5 12l5 5 9-10" />
                    </svg>
                  }
                </li>
              }
            } @empty {
              <li role="presentation" class="combo-empty">{{ emptyKey() | t }}</li>
            }
          </ul>
        </div>
      }
      <span class="visually-hidden" aria-live="polite">{{
        open() ? (countKey() | t: { count: '' + flat().length }) : ''
      }}</span>
    </div>
  `,
})
export class Combobox {
  readonly inputId = input.required<string>();
  readonly groups = input.required<readonly ComboGroup[]>();
  readonly value = input<string>('');
  readonly placeholder = input<string>('');
  readonly ariaLabel = input<string>('');
  readonly describedBy = input<string>('');
  readonly invalid = input(false);
  /** Text direction of the labels (e.g. 'ltr' for codes such as time-zone names). */
  readonly dir = input<string | null>(null);
  readonly emptyKey = input('combo.noMatch');
  readonly countKey = input('combo.results');
  readonly valueChange = output<string>();

  private readonly host = inject(ElementRef<HTMLElement>);
  private readonly list = viewChild<ElementRef<HTMLUListElement>>('list');

  protected readonly listId = `combo-list-${++nextId}`;
  protected readonly open = signal(false);
  protected readonly query = signal('');
  protected readonly activeIndex = signal(-1);

  protected readonly shown = computed(() => filterGroups(this.groups(), this.query()));
  protected readonly flat = computed(() => this.shown().flatMap((g) => g.options));
  private readonly indexes = computed(() => new Map(this.flat().map((o, i) => [o, i] as const)));
  protected readonly selectedLabel = computed(() => {
    const value = this.value();
    for (const group of this.groups()) {
      const found = group.options.find((o) => o.value === value);
      if (found) {
        return found.detail ? `${found.label} (${found.detail})` : found.label;
      }
    }
    return value;
  });

  protected optionId(index: number): string {
    return `${this.listId}-o${index}`;
  }

  protected indexOf(option: ComboOption): number {
    return this.indexes().get(option) ?? -1;
  }

  protected show(): void {
    if (this.open()) {
      return;
    }
    this.query.set('');
    this.open.set(true);
    this.activeIndex.set(
      Math.max(
        0,
        this.flat().findIndex((o) => o.value === this.value()),
      ),
    );
    this.scrollActive();
  }

  protected close(): void {
    this.open.set(false);
    this.query.set('');
    this.activeIndex.set(-1);
  }

  protected onInput(event: Event): void {
    this.query.set((event.target as HTMLInputElement).value);
    this.open.set(true);
    this.activeIndex.set(this.flat().length > 0 ? 0 : -1);
    this.scrollActive();
  }

  protected choose(option: ComboOption): void {
    this.valueChange.emit(option.value);
    this.close();
  }

  protected onKey(event: KeyboardEvent): void {
    const count = this.flat().length;
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        if (!this.open()) {
          this.show();
          return;
        }
        this.move(count === 0 ? -1 : (this.activeIndex() + 1) % count);
        return;
      case 'ArrowUp':
        event.preventDefault();
        if (!this.open()) {
          this.show();
          return;
        }
        this.move(count === 0 ? -1 : (this.activeIndex() - 1 + count) % count);
        return;
      case 'Home':
      case 'End':
        if (this.open() && count > 0) {
          event.preventDefault();
          this.move(event.key === 'Home' ? 0 : count - 1);
        }
        return;
      case 'Enter':
        if (this.open()) {
          event.preventDefault();
          const option = this.flat()[this.activeIndex()];
          if (option) {
            this.choose(option);
          }
        }
        return;
      case 'Escape':
        if (this.open()) {
          event.preventDefault();
          event.stopPropagation();
          this.close();
        }
        return;
      default:
        return;
    }
  }

  private move(index: number): void {
    this.activeIndex.set(index);
    this.scrollActive();
  }

  /** Keeps the highlighted option visible inside the fixed-height panel. */
  private scrollActive(): void {
    queueMicrotask(() =>
      requestAnimationFrame(() => {
        const list = this.list()?.nativeElement;
        const active = list?.querySelector<HTMLElement>('.combo-active');
        if (list && active) {
          const top = active.offsetTop;
          if (top < list.scrollTop) {
            list.scrollTop = top - 32;
          } else if (top + active.offsetHeight > list.scrollTop + list.clientHeight) {
            list.scrollTop = top + active.offsetHeight - list.clientHeight;
          }
        }
      }),
    );
  }

  /** Focuses the field (for labels and error links). */
  focus(): void {
    this.host.nativeElement.querySelector('input')?.focus();
  }
}
