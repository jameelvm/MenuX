import { Component, OnInit, computed, inject, input, signal, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import {
  CatalogApi,
  CatalogItem,
  CatalogSettings,
  FieldErrors,
  ModifierGroup,
  SaveResult,
} from '../../core/catalog';
import { I18n, TranslatePipe } from '../../core/i18n';
import { directionOf, formatList, languageName, pickText } from '../../core/localized';
import { MediaApi, renditionUrl } from '../../core/media';
import { ItemPlacement, MenusApi } from '../../core/menus';
import { formatDelta, formatMoney, parseDecimal } from '../../core/money';
import { ConfirmDialog } from '../../shared/confirm-dialog';
import { groupRule } from './group-rule';
import {
  ClientError,
  ItemForm,
  MAX_DESCRIPTION,
  MAX_NAME,
  newVariant,
  toForm,
  toRequest,
} from './item-form';
import { ItemPlacements } from './item-placements';
import { PhotoField } from './photo-field';

/**
 * Create or edit a catalog item (FR-CAT-01…07), following the Menu Studio "Menu Item Editor" design:
 * text per business language side by side, price or sizes, modifier groups, allergens and dietary tags
 * from the market pack, photo, and a guest preview. Saves send the loaded version; a 409 keeps the
 * person's edits on screen and offers the latest version (no automatic merge, as T9 option A).
 */
@Component({
  selector: 'adm-item-editor',
  imports: [FormsModule, RouterLink, TranslatePipe, PhotoField, ItemPlacements, ConfirmDialog],
  templateUrl: './item-editor.html',
})
export class ItemEditor implements OnInit {
  /** Route parameter; absent on /catalog/new. */
  readonly itemId = input<string>();

  private readonly access = inject(Access);
  /** Without it the form is only shown; the API refuses changes anyway. */
  protected readonly canEdit = computed(() => this.access.can('catalog.edit'));
  private readonly catalog = inject(CatalogApi);
  private readonly media = inject(MediaApi);
  private readonly menus = inject(MenusApi);
  private readonly router = inject(Router);
  protected readonly i18n = inject(I18n);

  protected readonly maxName = MAX_NAME;
  protected readonly maxDescription = MAX_DESCRIPTION;

  protected readonly settings = signal<CatalogSettings | null>(null);
  protected readonly item = signal<CatalogItem | null>(null);
  protected readonly groups = signal<readonly ModifierGroup[]>([]);
  protected form: ItemForm | null = null;

  protected readonly loadState = signal<'loading' | 'ready' | 'not-found' | 'failed'>('loading');
  protected readonly busy = signal(false);
  protected readonly notice = signal<{
    kind: 'error' | 'success';
    key: string;
    params?: Record<string, string>;
  } | null>(null);
  /** The menus with their own price for this item; saving sizes removes these (D7-8). */
  protected readonly menuPrices = signal<readonly ItemPlacement[]>([]);
  private readonly removeDialog = viewChild<ConfirmDialog>('removePrices');
  /** Raised after a save that may have changed menus, so that "On these menus" loads again. */
  protected readonly placementsRevision = signal(0);
  protected readonly conflict = signal(false);
  protected readonly clientErrors = signal<Readonly<Record<string, ClientError>>>({});
  protected readonly serverErrors = signal<FieldErrors>({});
  protected readonly previewLanguage = signal<string | null>(null);
  protected readonly previewPhoto = signal<string | null>(null);
  protected readonly groupToAttach = signal('');

  protected readonly isNew = computed(() => !this.itemId());
  protected readonly languages = computed(() => {
    const settings = this.settings();
    if (!settings) {
      return [];
    }
    return [
      settings.defaultLanguage,
      ...settings.supportedLanguages.filter((tag) => tag !== settings.defaultLanguage),
    ];
  });

  async ngOnInit(): Promise<void> {
    try {
      const [settings, groups] = await Promise.all([
        this.catalog.settings(),
        this.catalog.listGroups('active'),
      ]);
      this.settings.set(settings);
      this.groups.set(groups);
      this.previewLanguage.set(settings.defaultLanguage);
      const id = this.itemId();
      const item = id ? await this.catalog.getItem(id) : null;
      this.load(item, settings);
    } catch (error) {
      this.loadState.set((error as { status?: number })?.status === 404 ? 'not-found' : 'failed');
    }
  }

  // ------------------------------------------------------------------ text helpers

  protected languageLabel(tag: string): string {
    return languageName(tag, this.i18n.lang());
  }

  protected dir(tag: string): string {
    return directionOf(tag);
  }

  protected money(amount: number): string {
    const settings = this.settings()!;
    return formatMoney(
      { amount, currency: settings.currency },
      settings.currencyMinorUnits,
      this.i18n.lang(),
    );
  }

  protected groupName(group: ModifierGroup): string {
    return pickText(group.name, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  protected groupRule(group: ModifierGroup): string {
    return groupRule(group, this.i18n);
  }

  protected groupOptions(group: ModifierGroup): string {
    const settings = this.settings()!;
    return group.options
      .map((option) => {
        const name = pickText(option.name, this.i18n.lang(), settings.defaultLanguage);
        const delta = formatDelta(option.priceDelta, settings.currencyMinorUnits, this.i18n.lang());
        return delta ? `${name} ${delta}` : name;
      })
      .join(' · ');
  }

  /** Message for a field: our own check first, then the API's (its texts are English only). */
  protected fieldError(field: string): string | null {
    const client = this.clientErrors()[field];
    if (client) {
      return this.i18n.t(client.key, client.params);
    }
    const server = this.serverErrors()[field]?.[0];
    if (!server) {
      return null;
    }
    return this.i18n.lang() === 'en' ? server : this.i18n.t('error.field');
  }

  protected hasError(field: string): boolean {
    return !!this.clientErrors()[field] || !!this.serverErrors()[field];
  }

  protected allergenLabel(code: string): string {
    return this.i18n.t(`allergen.${code}`);
  }

  // ------------------------------------------------------------------ form actions

  protected toggle(list: string[], code: string): void {
    const index = list.indexOf(code);
    if (index >= 0) {
      list.splice(index, 1);
    } else {
      list.push(code);
    }
  }

  protected addVariant(): void {
    const form = this.form!;
    if (form.variants.length === 0) {
      // The single price becomes the first size, so nothing typed is lost.
      const first = newVariant(this.languages());
      first.price = form.price;
      first.calories = form.calories;
      form.variants.push(first);
      form.price = '';
      form.calories = '';
    }
    form.variants.push(newVariant(this.languages()));
  }

  protected removeVariant(index: number): void {
    const form = this.form!;
    const [removed] = form.variants.splice(index, 1);
    if (form.variants.length === 1 && removed) {
      // Only one size remains: back to a single price.
      const last = form.variants.pop()!;
      form.price = last.price;
      form.calories = last.calories;
    }
  }

  protected attachableGroups(): readonly ModifierGroup[] {
    const attached = this.form?.modifierGroupIds ?? [];
    return this.groups().filter((group) => !attached.includes(group.id));
  }

  protected attachedGroups(): { id: string; group: ModifierGroup | null }[] {
    return (this.form?.modifierGroupIds ?? []).map((id) => ({
      id,
      group: this.groups().find((group) => group.id === id) ?? null,
    }));
  }

  protected attach(): void {
    const id = this.groupToAttach();
    if (id && this.form && !this.form.modifierGroupIds.includes(id)) {
      this.form.modifierGroupIds.push(id);
    }
    this.groupToAttach.set('');
  }

  protected detach(id: string): void {
    const list = this.form!.modifierGroupIds;
    list.splice(list.indexOf(id), 1);
  }

  protected async photoChanged(id: string | null): Promise<void> {
    this.form!.imageAssetId = id;
    await this.refreshPreviewPhoto();
  }

  // ------------------------------------------------------------------ preview

  protected previewText(text: Record<string, string>): string {
    const tag = this.previewLanguage() ?? '';
    return (text[tag] ?? '').trim() || (text[this.settings()!.defaultLanguage] ?? '').trim();
  }

  protected previewPrice(): string {
    const form = this.form!;
    const settings = this.settings()!;
    const amounts =
      form.variants.length > 0
        ? form.variants.map((v) => parseDecimal(v.price, settings.currencyMinorUnits))
        : [parseDecimal(form.price, settings.currencyMinorUnits)];
    const valid = amounts.filter((a): a is number => a !== null && !Number.isNaN(a));
    return valid.length > 0 ? this.money(Math.min(...valid)) : '';
  }

  protected previewSizes(): string {
    const settings = this.settings()!;
    return this.form!.variants.slice(1)
      .map((v) => {
        const amount = parseDecimal(v.price, settings.currencyMinorUnits);
        const name = this.previewText(v.name);
        return amount !== null && !Number.isNaN(amount) ? `${name} ${this.money(amount)}` : name;
      })
      .filter((text) => !!text)
      .join(' · ');
  }

  protected previewAllergens(): string {
    const codes = this.settings()!.allergenScheme.codes.filter((c) =>
      this.form!.allergens.includes(c),
    );
    return formatList(
      codes.map((code) => this.allergenLabel(code)),
      this.i18n.lang(),
    );
  }

  // ------------------------------------------------------------------ save

  /**
   * An item with sizes can't also have a menu price (D7-8). While it has sizes, the page shows the menu
   * prices in a red box; saving asks once more, then removes exactly the prices shown there.
   */
  protected async save(confirmed = false): Promise<void> {
    const settings = this.settings();
    const form = this.form;
    if (!settings || !form || this.busy()) {
      return;
    }
    this.notice.set(null);
    this.serverErrors.set({});
    const built = toRequest(form, settings, this.item()?.version ?? null);
    if (built.errors) {
      this.clientErrors.set(built.errors);
      this.notice.set({ kind: 'error', key: 'form.checkFields' });
      return;
    }
    this.clientErrors.set({});
    const id = this.itemId();
    const shown = id && form.variants.length > 0 ? this.menuPrices() : [];
    if (shown.length > 0 && !confirmed) {
      this.removeDialog()?.open();
      return;
    }
    this.busy.set(true);
    const result = id
      ? await this.catalog.updateItem(id, built.request)
      : await this.catalog.createItem(built.request);
    // Sizes first: if the save is refused, no menu price is lost.
    const kept = id && result.kind === 'saved' ? await this.removePrices(id, shown) : [];
    this.busy.set(false);
    await this.handle(result, id ? 'form.saved' : 'item.created');
    if (id && result.kind === 'saved') {
      this.placementsRevision.update((n) => n + 1);
    }
    if (shown.length > 0 && result.kind === 'saved') {
      this.notice.set(
        kept.length > 0
          ? {
              kind: 'error',
              key: 'item.menuPricesKept',
              params: { menus: formatList(kept, this.i18n.lang()) },
            }
          : { kind: 'success', key: 'item.menuPricesRemoved' },
      );
    }
  }

  protected placementsLoaded(placements: readonly ItemPlacement[]): void {
    // Archived menus are read-only; their conflict is marked again if they are restored.
    this.menuPrices.set(placements.filter((p) => p.priceOverride && p.menuStatus !== 'archived'));
  }

  protected menuName(placement: ItemPlacement): string {
    return pickText(placement.menuName, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  /** Removes the menu prices that were shown; returns the names of the menus that still have theirs. */
  private async removePrices(
    itemId: string,
    prices: readonly ItemPlacement[],
  ): Promise<readonly string[]> {
    const kept = new Set<string>();
    for (const shown of prices) {
      if (!(await this.removePrice(itemId, shown))) {
        kept.add(this.menuName(shown));
      }
    }
    return [...kept];
  }

  private async removePrice(itemId: string, shown: ItemPlacement): Promise<boolean> {
    try {
      const menu = await this.menus.get(shown.menuId);
      const placement = menu.sections
        .find((s) => s.id === shown.sectionId)
        ?.items.find((p) => p.itemId === itemId);
      if (!placement?.priceOverride) {
        return true; // someone else already removed it
      }
      if (placement.priceOverride.amount !== shown.priceOverride?.amount) {
        return false; // changed since it was shown: the owner hasn't seen this one
      }
      const settings = { priceOverride: null, hidden: placement.hidden };
      const result = await this.menus.updateItem(
        shown.menuId,
        shown.sectionId,
        itemId,
        settings,
        menu.draftVersion,
      );
      return result.kind === 'saved';
    } catch {
      return false;
    }
  }

  protected async setStatus(status: 'active' | 'archived'): Promise<void> {
    const item = this.item();
    if (!item || this.busy()) {
      return;
    }
    this.busy.set(true);
    const result = await this.catalog.setItemStatus(item.id, status, item.version);
    this.busy.set(false);
    await this.handle(result, status === 'archived' ? 'item.archivedDone' : 'item.restoredDone');
  }

  /** Conflict: load the latest version (the person chose to discard their unsaved edits). */
  protected async reloadLatest(): Promise<void> {
    const id = this.itemId();
    if (!id) {
      return;
    }
    this.busy.set(true);
    try {
      this.load(await this.catalog.getItem(id), this.settings()!);
      this.notice.set(null);
    } catch {
      this.notice.set({ kind: 'error', key: 'error.generic' });
    } finally {
      this.busy.set(false);
    }
  }

  private async handle(result: SaveResult<CatalogItem>, successKey: string): Promise<void> {
    switch (result.kind) {
      case 'saved':
        if (this.isNew()) {
          await this.router.navigate(['/catalog', result.value.id], {
            state: { notice: successKey },
          });
          return;
        }
        this.item.set(result.value);
        this.conflict.set(false);
        this.notice.set({ kind: 'success', key: successKey });
        return;
      case 'invalid':
        this.serverErrors.set(result.errors);
        this.notice.set({ kind: 'error', key: 'form.checkFields' });
        return;
      case 'conflict':
        this.conflict.set(true);
        return;
      case 'not-found':
        this.loadState.set('not-found');
        return;
      case 'forbidden':
        this.notice.set({ kind: 'error', key: 'error.forbidden' });
        return;
      default:
        this.notice.set({ kind: 'error', key: 'error.generic' });
    }
  }

  private load(item: CatalogItem | null, settings: CatalogSettings): void {
    this.item.set(item);
    this.form = toForm(item, settings);
    this.conflict.set(false);
    this.clientErrors.set({});
    this.serverErrors.set({});
    this.loadState.set('ready');
    const notice = (history.state as { notice?: string } | null)?.notice;
    if (notice && item) {
      this.notice.set({ kind: 'success', key: notice });
      history.replaceState({ ...history.state, notice: undefined }, '');
    }
    void this.refreshPreviewPhoto();
  }

  private async refreshPreviewPhoto(): Promise<void> {
    const id = this.form?.imageAssetId;
    if (!id) {
      this.previewPhoto.set(null);
      return;
    }
    try {
      const asset = await this.media.get(id);
      this.previewPhoto.set(
        asset !== 'missing' && asset.status === 'ready' ? renditionUrl(asset, 400) : null,
      );
    } catch {
      this.previewPhoto.set(null);
    }
  }
}
