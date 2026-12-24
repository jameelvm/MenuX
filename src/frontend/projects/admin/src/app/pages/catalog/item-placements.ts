import { Component, effect, inject, input, output, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { I18n, TranslatePipe } from '../../core/i18n';
import { pickLanguage, pickText } from '../../core/localized';
import { ItemPlacement, MenusApi } from '../../core/menus';
import { formatMoney } from '../../core/money';

/**
 * "On these menus" in the item editor (design: "On the Dinner menu"): every menu and section that places the
 * item, with its menu price and flags, linking to the menu editor.
 */
@Component({
  selector: 'adm-item-placements',
  imports: [RouterLink, TranslatePipe],
  template: `
    @switch (state()) {
      @case ('loading') {
        <p class="muted small" role="status">{{ 'common.loading' | t }}</p>
      }
      @case ('failed') {
        <p class="muted small">{{ 'error.generic' | t }}</p>
      }
      @default {
        @if (placements().length === 0) {
          <p class="muted">{{ 'item.onMenusNone' | t }}</p>
        } @else {
          <ul class="placement-summary">
            @for (p of placements(); track p.menuId + p.sectionId) {
              <li>
                <a [routerLink]="['/menus', p.menuId]" class="placement-summary-link">
                  <span class="grow">
                    <strong
                      ><bdi [attr.lang]="lang(p.menuName)">{{ text(p.menuName) }}</bdi></strong
                    >
                    <span class="muted">
                      · <bdi [attr.lang]="lang(p.sectionName)">{{ text(p.sectionName) }}</bdi></span
                    >
                  </span>
                  @if (p.menuStatus === 'archived') {
                    <span class="chip">{{ 'menus.status.archived' | t }}</span>
                  }
                  @if (p.soldOut) {
                    <span class="chip chip-warning">{{ 'menu.soldOut' | t }}</span>
                  }
                  @if (p.hidden) {
                    <span class="chip">{{ 'menu.hidden' | t }}</span>
                  }
                  @if (p.priceOverride && hasSizes()) {
                    <span class="chip chip-warning">{{ 'menu.priceConflict' | t }}</span>
                  }
                  @if (p.priceOverride; as price) {
                    <span class="small"
                      >{{ 'menu.menuPrice' | t }}:
                      <bdi>{{ money(price.amount, price.currency) }}</bdi></span
                    >
                  }
                </a>
              </li>
            }
          </ul>
        }
      }
    }
  `,
})
export class ItemPlacements {
  readonly itemId = input.required<string>();
  readonly defaultLanguage = input.required<string>();
  readonly minorUnits = input.required<number>();
  readonly hasSizes = input(false);
  /** A new value loads the list again. */
  readonly revision = input(0);
  /** The list as shown; empty when it couldn't be loaded. */
  readonly loaded = output<readonly ItemPlacement[]>();

  private readonly menus = inject(MenusApi);
  private readonly i18n = inject(I18n);
  protected readonly placements = signal<readonly ItemPlacement[]>([]);
  protected readonly state = signal<'loading' | 'ready' | 'failed'>('loading');

  constructor() {
    effect(() => {
      const id = this.itemId();
      this.revision();
      untracked(() => void this.load(id));
    });
  }

  protected text(value: Readonly<Record<string, string>>): string {
    return pickText(value, this.i18n.lang(), this.defaultLanguage());
  }

  protected lang(value: Readonly<Record<string, string>>): string {
    return pickLanguage(value, this.i18n.lang(), this.defaultLanguage());
  }

  protected money(amount: number, currency: string): string {
    return formatMoney({ amount, currency }, this.minorUnits(), this.i18n.lang());
  }

  private async load(id: string): Promise<void> {
    this.state.set('loading');
    try {
      this.placements.set(await this.menus.placementsOf(id));
      this.state.set('ready');
    } catch {
      this.placements.set([]);
      this.state.set('failed');
    }
    this.loaded.emit(this.placements());
  }
}
