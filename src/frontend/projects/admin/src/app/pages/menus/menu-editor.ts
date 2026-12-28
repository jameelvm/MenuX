import { Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import {
  CatalogApi,
  CatalogItem,
  CatalogSettings,
  CatalogStatus,
  FieldErrors,
} from '../../core/catalog';
import { I18n, TranslatePipe } from '../../core/i18n';
import { compact, directionOf, languageName, pickLanguage, pickText } from '../../core/localized';
import { MediaApi, renditionUrl } from '../../core/media';
import {
  DesignChoice,
  Location,
  MenuDraft,
  MenuResult,
  MenusApi,
  Placement,
  Section,
  WEEKDAYS,
  Weekday,
  savedChoice,
} from '../../core/menus';
import { formatMoney, parseDecimal, toDecimalText } from '../../core/money';
import { Icon, IconName } from '../../shared/icon';
import { ClientError, MAX_DESCRIPTION, MAX_NAME, emptyText } from '../catalog/item-form';
import { lacksTaxSetting } from '../locations/location-form';
import { DesignPanel } from './design-panel';
import { placeRelative, step } from './menu-order';
import { PublishPanel } from './publish-panel';
import {
  OverrideForm,
  ScheduleForm,
  WindowForm,
  isOvernight,
  toSchedule,
  toScheduleForm,
} from './schedule-form';
import { VersionHistory } from './version-history';

export const MENU_TABS = [
  'content',
  'design',
  'locations',
  'schedule',
  'details',
  'history',
] as const;
type Tab = (typeof MENU_TABS)[number];

const TAB_ICONS: Record<Tab, IconName> = {
  content: 'menus',
  design: 'design',
  locations: 'locations',
  schedule: 'schedule',
  details: 'details',
  history: 'history',
};
type Drag =
  | { readonly kind: 'item'; readonly sectionId: string; readonly itemId: string }
  | { readonly kind: 'section'; readonly sectionId: string };
type DropMark = { readonly key: string; readonly position: 'before' | 'after' };

interface SectionForm {
  name: Record<string, string>;
  description: Record<string, string>;
  hidden: boolean;
}

interface PlacementForm {
  price: string;
  hidden: boolean;
  moveTo: string;
}

export const MAX_LOCATIONS = 90;

/**
 * Menu editor (FR-MENU-01/02/05/06/09): sections and items in display order with drag-and-drop and move
 * buttons, per-menu price override, hidden and sold-out flags, locations (≤ 90, F4), schedule (D4-6) and
 * menu details. Every change sends the loaded draft version; a 409 keeps the person's unsaved values on
 * screen and offers the latest version (T9 option A, D4-4). Guests see changes after the next publish.
 */
@Component({
  selector: 'adm-menu-editor',
  imports: [DesignPanel, Icon, PublishPanel, RouterLink, TranslatePipe, VersionHistory],
  templateUrl: './menu-editor.html',
})
export class MenuEditor implements OnInit {
  readonly menuId = input.required<string>();

  private readonly api = inject(MenusApi);
  private readonly catalog = inject(CatalogApi);
  private readonly media = inject(MediaApi);
  protected readonly i18n = inject(I18n);

  protected readonly maxName = MAX_NAME;
  protected readonly maxDescription = MAX_DESCRIPTION;
  protected readonly maxLocations = MAX_LOCATIONS;
  protected readonly weekdays = WEEKDAYS;
  protected readonly tabs = MENU_TABS;
  protected readonly tabIcons = TAB_ICONS;

  protected readonly loadState = signal<'loading' | 'ready' | 'not-found' | 'failed'>('loading');
  protected readonly draft = signal<MenuDraft | null>(null);
  protected readonly settings = signal<CatalogSettings | null>(null);
  protected readonly items = signal<Readonly<Record<string, CatalogItem>>>({});
  protected readonly thumbs = signal<Readonly<Record<string, string | null>>>({});
  protected readonly allLocations = signal<readonly Location[]>([]);
  protected readonly tab = signal<Tab>('content');
  protected readonly busy = signal(false);
  protected readonly conflict = signal(false);
  protected readonly notice = signal<{ kind: 'error' | 'success'; text: string } | null>(null);
  protected readonly clientErrors = signal<Readonly<Record<string, ClientError>>>({});

  // Content tab state
  protected readonly newSectionOpen = signal(false);
  protected newSection: Record<string, string> = {};
  protected readonly editingSection = signal<string | null>(null);
  protected sectionForm: SectionForm | null = null;
  protected readonly confirmRemoveSection = signal<string | null>(null);
  protected readonly pickerFor = signal<string | null>(null);
  protected readonly pickerQuery = signal('');
  protected readonly openPlacement = signal<string | null>(null);
  protected placementForm: PlacementForm | null = null;
  protected readonly drag = signal<Drag | null>(null);
  protected readonly dropMark = signal<DropMark | null>(null);

  // Other tabs (kept when other parts are saved; reset on load and after their own save)
  protected locationSelection: string[] = [];
  protected scheduleForm: ScheduleForm = toScheduleForm(null);
  protected readonly designChoice = signal<DesignChoice | null>(null);
  protected details: { name: Record<string, string>; description: Record<string, string> } = {
    name: {},
    description: {},
  };

  private readonly access = inject(Access);
  protected readonly archived = computed(() => this.draft()?.status === 'archived');
  /** By role and locations; the API checks every change again (D5-8). */
  protected readonly canEdit = computed(() =>
    this.access.canAt('menu.edit', this.draft()?.locationIds ?? []),
  );
  protected readonly readOnly = computed(() => this.archived() || !this.canEdit());
  /** Location staff can't edit a menu, but they do mark items as sold out: right in the list. */
  protected readonly soldOutOnly = computed(
    () =>
      !this.archived() &&
      !this.canEdit() &&
      this.access.canAt('item.sold_out', this.draft()?.locationIds ?? []),
  );
  protected readonly canPublish = computed(() =>
    this.access.canAt('menu.publish', this.draft()?.locationIds ?? []),
  );
  protected readonly languages = computed(() => {
    const s = this.settings();
    return s
      ? [s.defaultLanguage, ...s.supportedLanguages.filter((t) => t !== s.defaultLanguage)]
      : [];
  });
  protected readonly itemCount = computed(
    () => this.draft()?.sections.reduce((n, s) => n + s.items.length, 0) ?? 0,
  );

  /** Items with sizes that also have a menu price, hidden ones too (D7-8). */
  protected readonly priceConflicts = computed(
    () =>
      this.draft()?.sections.reduce(
        (n, s) => n + s.items.filter((p) => this.hasPriceConflict(p)).length,
        0,
      ) ?? 0,
  );
  /** The menu's locations whose tax setting isn't chosen yet (D7-9). */
  protected readonly untaxedLocations = computed(() => {
    const assigned = new Set(this.draft()?.locationIds);
    return this.allLocations()
      .filter((l) => assigned.has(l.id) && lacksTaxSetting(l))
      .map((l) => l.id);
  });

  async ngOnInit(): Promise<void> {
    try {
      const [settings, draft, locations] = await Promise.all([
        this.catalog.settings(),
        this.api.get(this.menuId()),
        this.api.locations(),
      ]);
      this.settings.set(settings);
      this.allLocations.set(locations);
      await this.loadCatalog();
      this.load(draft);
    } catch (error) {
      this.loadState.set((error as { status?: number })?.status === 404 ? 'not-found' : 'failed');
    }
  }

  // ------------------------------------------------------------------ text helpers

  protected text(value: Readonly<Record<string, string>> | null | undefined): string {
    return pickText(value, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  protected textLang(value: Readonly<Record<string, string>> | null | undefined): string {
    return pickLanguage(value, this.i18n.lang(), this.settings()?.defaultLanguage ?? '');
  }

  protected languageLabel(tag: string): string {
    return languageName(tag, this.i18n.lang());
  }

  protected dir(tag: string): string {
    return directionOf(tag);
  }

  protected dayLabel(day: Weekday): string {
    return this.i18n.t(`day.${day}`);
  }

  /** A count text: `<key>One` for exactly one, otherwise `<key>` with {count}. */
  protected count(key: string, n: number): string {
    return n === 1 ? this.i18n.t(`${key}One`) : this.i18n.t(key, { count: String(n) });
  }

  protected summary(menu: MenuDraft): string {
    return [
      this.count('menu.sectionCount', menu.sections.length),
      this.count('menu.itemCount', this.itemCount()),
      this.count('menu.locationCount', menu.locationIds.length),
    ].join(' · ');
  }

  protected money(amount: number): string {
    const s = this.settings()!;
    return formatMoney({ amount, currency: s.currency }, s.currencyMinorUnits, this.i18n.lang());
  }

  protected value(event: Event): string {
    return (event.target as HTMLInputElement).value;
  }

  protected checked(event: Event): boolean {
    return (event.target as HTMLInputElement).checked;
  }

  protected item(id: string): CatalogItem | null {
    return this.items()[id] ?? null;
  }

  protected itemName(id: string): string {
    const item = this.item(id);
    return item ? this.text(item.name) : this.i18n.t('menu.itemUnavailable');
  }

  /** Catalog price: the single price, or the lowest size price. */
  protected basePrice(id: string): number | null {
    const item = this.item(id);
    if (!item) {
      return null;
    }
    return item.variants.length > 0
      ? Math.min(...item.variants.map((v) => v.price.amount))
      : (item.price?.amount ?? null);
  }

  protected hasSizes(id: string): boolean {
    return (this.item(id)?.variants.length ?? 0) > 0;
  }

  /** Each size has its own price, so a menu price on such an item must be resolved by the owner (D7-8). */
  protected hasPriceConflict(placement: Placement): boolean {
    return placement.priceOverride !== null && this.hasSizes(placement.itemId);
  }

  protected priceText(placement: Placement): string {
    if (placement.priceOverride) {
      return this.money(placement.priceOverride.amount);
    }
    const base = this.basePrice(placement.itemId);
    if (base === null) {
      return '';
    }
    const item = this.item(placement.itemId)!;
    return item.variants.length > 0
      ? this.i18n.t('menu.priceFrom', { price: this.money(base) })
      : this.money(base);
  }

  protected sectionName(section: Section): string {
    return this.text(section.name) || this.i18n.t('menu.untitledSection');
  }

  protected locationName(id: string): string {
    return (
      this.allLocations().find((l) => l.id === id)?.name ?? this.i18n.t('menu.unknownLocation')
    );
  }

  protected fieldError(field: string): string | null {
    const error = this.clientErrors()[field];
    return error ? this.i18n.t(error.key, error.params) : null;
  }

  protected isOvernight(window: WindowForm): boolean {
    return isOvernight(window);
  }

  // ------------------------------------------------------------------ sections

  protected openNewSection(): void {
    this.newSection = emptyText(this.languages());
    this.clientErrors.set({});
    this.newSectionOpen.set(true);
  }

  protected async addSection(): Promise<void> {
    const name = compact(this.newSection);
    if (!name[this.settings()!.defaultLanguage]) {
      this.clientErrors.set({ newSection: { key: 'menu.error.sectionName' } });
      return;
    }
    if (await this.run((v) => this.api.addSection(this.menuId(), name, v))) {
      this.newSectionOpen.set(false);
    }
  }

  protected startEditSection(section: Section): void {
    this.sectionForm = {
      name: { ...emptyText(this.languages()), ...section.name },
      description: { ...emptyText(this.languages()), ...section.description },
      hidden: section.hidden,
    };
    this.clientErrors.set({});
    this.editingSection.set(section.id);
  }

  protected async saveSection(sectionId: string): Promise<void> {
    const form = this.sectionForm!;
    const name = compact(form.name);
    if (!name[this.settings()!.defaultLanguage]) {
      this.clientErrors.set({ sectionName: { key: 'menu.error.sectionName' } });
      return;
    }
    const body = { name, description: compact(form.description), hidden: form.hidden };
    if (await this.run((v) => this.api.updateSection(this.menuId(), sectionId, body, v))) {
      this.editingSection.set(null);
    }
  }

  protected async removeSection(sectionId: string): Promise<void> {
    if (await this.run((v) => this.api.removeSection(this.menuId(), sectionId, v))) {
      this.confirmRemoveSection.set(null);
    }
  }

  protected async stepSection(sectionId: string, direction: -1 | 1): Promise<void> {
    const ids = this.draft()!.sections.map((s) => s.id);
    const target = step(ids, sectionId, direction);
    if (target) {
      await this.run((v) => this.api.moveSection(this.menuId(), sectionId, target.afterId, v));
    }
  }

  // ------------------------------------------------------------------ items

  protected togglePicker(sectionId: string): void {
    this.pickerQuery.set('');
    this.pickerFor.set(this.pickerFor() === sectionId ? null : sectionId);
  }

  /** Active catalog items not yet in the section, filtered by the search text. */
  protected pickable(section: Section): CatalogItem[] {
    const placed = new Set(section.items.map((p) => p.itemId));
    const query = this.pickerQuery().trim().toLocaleLowerCase();
    return Object.values(this.items())
      .filter((item) => item.status === 'active' && !placed.has(item.id))
      .filter(
        (item) =>
          !query ||
          Object.values(item.name).some((name) => name.toLocaleLowerCase().includes(query)),
      )
      .sort((a, b) => this.text(a.name).localeCompare(this.text(b.name), this.i18n.lang()));
  }

  protected async addItem(sectionId: string, itemId: string): Promise<void> {
    await this.run((v) => this.api.addItem(this.menuId(), sectionId, itemId, v));
  }

  protected togglePlacement(section: Section, placement: Placement): void {
    const key = placementKey(section.id, placement.itemId);
    if (this.openPlacement() === key) {
      this.openPlacement.set(null);
      return;
    }
    const s = this.settings()!;
    this.placementForm = {
      price: toDecimalText(placement.priceOverride?.amount, s.currencyMinorUnits),
      hidden: placement.hidden,
      moveTo: '',
    };
    this.clientErrors.set({});
    this.openPlacement.set(key);
  }

  protected isOpen(section: Section, placement: Placement): boolean {
    return this.openPlacement() === placementKey(section.id, placement.itemId);
  }

  protected async savePlacement(section: Section, placement: Placement): Promise<void> {
    const s = this.settings()!;
    const form = this.placementForm!;
    const amount = parseDecimal(form.price, s.currencyMinorUnits);
    if (Number.isNaN(amount)) {
      this.clientErrors.set({
        placementPrice: {
          key: 'item.error.priceFormat',
          params: { example: toDecimalText(1450, s.currencyMinorUnits) },
        },
      });
      return;
    }
    const settings = {
      priceOverride: amount === null ? null : { amount, currency: s.currency },
      hidden: form.hidden,
    };
    if (
      await this.run((v) =>
        this.api.updateItem(this.menuId(), section.id, placement.itemId, settings, v),
      )
    ) {
      this.openPlacement.set(null);
    }
  }

  /** Resolves a price conflict; the item's other settings stay as saved. */
  protected async removeMenuPrice(section: Section, placement: Placement): Promise<void> {
    const settings = { priceOverride: null, hidden: placement.hidden };
    if (
      await this.run((v) =>
        this.api.updateItem(this.menuId(), section.id, placement.itemId, settings, v),
      )
    ) {
      this.openPlacement.set(null);
    }
  }

  protected async setSoldOut(
    section: Section,
    placement: Placement,
    soldOut: boolean,
  ): Promise<void> {
    await this.run((v) =>
      this.api.setSoldOut(this.menuId(), section.id, placement.itemId, soldOut, v),
    );
  }

  protected async removeItem(section: Section, placement: Placement): Promise<void> {
    if (
      await this.run((v) => this.api.removeItem(this.menuId(), section.id, placement.itemId, v))
    ) {
      this.openPlacement.set(null);
    }
  }

  protected async stepItem(
    section: Section,
    placement: Placement,
    direction: -1 | 1,
  ): Promise<void> {
    const ids = section.items.map((p) => p.itemId);
    const target = step(ids, placement.itemId, direction);
    if (target) {
      await this.run((v) =>
        this.api.moveItem(this.menuId(), section.id, placement.itemId, null, target.afterId, v),
      );
    }
  }

  /** Sections the item could move to (not its own, and not one that already has it). */
  protected moveTargets(section: Section, placement: Placement): Section[] {
    return this.draft()!.sections.filter(
      (s) => s.id !== section.id && !s.items.some((p) => p.itemId === placement.itemId),
    );
  }

  protected async moveToSection(section: Section, placement: Placement): Promise<void> {
    const to = this.placementForm?.moveTo;
    const target = this.draft()!.sections.find((s) => s.id === to);
    if (!target) {
      return;
    }
    const last = target.items.at(-1)?.itemId ?? null;
    if (
      await this.run((v) =>
        this.api.moveItem(this.menuId(), section.id, placement.itemId, target.id, last, v),
      )
    ) {
      this.openPlacement.set(null);
    }
  }

  // ------------------------------------------------------------------ drag and drop

  protected dragStart(event: DragEvent, drag: Drag): void {
    if (this.readOnly() || this.busy()) {
      event.preventDefault();
      return;
    }
    event.stopPropagation();
    event.dataTransfer?.setData('text/plain', drag.kind === 'item' ? drag.itemId : drag.sectionId);
    if (event.dataTransfer) {
      event.dataTransfer.effectAllowed = 'move';
    }
    this.drag.set(drag);
  }

  protected dragEnd(): void {
    this.drag.set(null);
    this.dropMark.set(null);
  }

  /** Over an item row: an item drops before or after it. */
  protected overItem(event: DragEvent, section: Section, placement: Placement): void {
    if (this.drag()?.kind !== 'item') {
      return;
    }
    event.preventDefault();
    event.stopPropagation();
    this.dropMark.set({ key: placementKey(section.id, placement.itemId), position: half(event) });
  }

  protected async dropOnItem(
    event: DragEvent,
    section: Section,
    placement: Placement,
  ): Promise<void> {
    const drag = this.drag();
    if (drag?.kind !== 'item') {
      return;
    }
    event.preventDefault();
    event.stopPropagation();
    await this.moveDragged(drag, section, placement.itemId, half(event));
  }

  /** Over the end of a section's list (or an empty section): an item drops at the end. */
  protected overSectionEnd(event: DragEvent, section: Section): void {
    if (this.drag()?.kind !== 'item') {
      return;
    }
    event.preventDefault();
    this.dropMark.set({ key: `end:${section.id}`, position: 'after' });
  }

  protected async dropOnSectionEnd(event: DragEvent, section: Section): Promise<void> {
    const drag = this.drag();
    if (drag?.kind !== 'item') {
      return;
    }
    event.preventDefault();
    await this.moveDragged(drag, section, null, 'after');
  }

  /** Over a section header: a section drops before or after it. */
  protected overSection(event: DragEvent, section: Section): void {
    if (this.drag()?.kind !== 'section') {
      return;
    }
    event.preventDefault();
    this.dropMark.set({ key: `section:${section.id}`, position: half(event) });
  }

  protected async dropOnSection(event: DragEvent, section: Section): Promise<void> {
    const drag = this.drag();
    if (drag?.kind !== 'section') {
      return;
    }
    event.preventDefault();
    const position = half(event);
    this.dragEnd();
    const ids = this.draft()!.sections.map((s) => s.id);
    const target = placeRelative(ids, drag.sectionId, section.id, position);
    if (target) {
      await this.run((v) => this.api.moveSection(this.menuId(), drag.sectionId, target.afterId, v));
    }
  }

  protected mark(key: string): 'before' | 'after' | null {
    const mark = this.dropMark();
    return mark?.key === key ? mark.position : null;
  }

  protected placementKey(section: Section, placement: Placement): string {
    return placementKey(section.id, placement.itemId);
  }

  private async moveDragged(
    drag: Extract<Drag, { kind: 'item' }>,
    section: Section,
    targetItemId: string | null,
    position: 'before' | 'after',
  ): Promise<void> {
    this.dragEnd();
    const sameSection = drag.sectionId === section.id;
    if (!sameSection && section.items.some((p) => p.itemId === drag.itemId)) {
      this.notice.set({ kind: 'error', text: this.i18n.t('menu.error.alreadyInSection') });
      return;
    }
    const ids = section.items.map((p) => p.itemId);
    const target = placeRelative(ids, drag.itemId, targetItemId, position);
    if (!target) {
      return;
    }
    await this.run((v) =>
      this.api.moveItem(
        this.menuId(),
        drag.sectionId,
        drag.itemId,
        sameSection ? null : section.id,
        target.afterId,
        v,
      ),
    );
  }

  // ------------------------------------------------------------------ locations

  protected toggleLocation(id: string, on: boolean): void {
    this.locationSelection = on
      ? [...new Set([...this.locationSelection, id])]
      : this.locationSelection.filter((l) => l !== id);
  }

  protected async saveLocations(): Promise<void> {
    if (this.locationSelection.length > MAX_LOCATIONS) {
      this.clientErrors.set({
        locations: { key: 'menu.error.tooManyLocations', params: { max: String(MAX_LOCATIONS) } },
      });
      return;
    }
    this.clientErrors.set({});
    if (
      await this.run(
        (v) => this.api.setLocations(this.menuId(), this.locationSelection, v),
        'form.saved',
      )
    ) {
      this.locationSelection = [...this.draft()!.locationIds];
    }
  }

  // ------------------------------------------------------------------ schedule

  protected addWindow(list: WindowForm[]): void {
    list.push({ start: '09:00', end: '17:00' });
  }

  protected removeAt<T>(list: T[], index: number): void {
    list.splice(index, 1);
  }

  protected addOverride(): void {
    const now = new Date();
    const pad = (n: number) => String(n).padStart(2, '0');
    const today = `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
    this.scheduleForm.overrides.push({ from: today, to: today, closed: true, windows: [] });
  }

  protected setOverrideClosed(override: OverrideForm, closed: boolean): void {
    override.closed = closed;
    if (!closed && override.windows.length === 0) {
      this.addWindow(override.windows);
    }
  }

  /** The API index of a weekly window (Monday-to-Sunday order), for error messages. */
  protected weeklyIndex(day: Weekday, index: number): number {
    let offset = 0;
    for (const d of WEEKDAYS) {
      if (d === day) {
        return offset + index;
      }
      offset += this.scheduleForm.weekly[d].length;
    }
    return -1;
  }

  protected async saveSchedule(): Promise<void> {
    const built = toSchedule(this.scheduleForm);
    if (built.errors) {
      this.clientErrors.set(built.errors);
      this.notice.set({ kind: 'error', text: this.i18n.t('form.checkFields') });
      return;
    }
    this.clientErrors.set({});
    if (
      await this.run((v) => this.api.setSchedule(this.menuId(), built.schedule, v), 'form.saved')
    ) {
      this.scheduleForm = toScheduleForm(this.draft()!.schedule);
    }
  }

  // ------------------------------------------------------------------ design

  protected savedDesign(): DesignChoice | null {
    const draft = this.draft();
    return draft && savedChoice(draft);
  }

  protected designChanged(): boolean {
    return designText(this.designChoice()) !== designText(this.savedDesign());
  }

  protected async saveDesign(): Promise<void> {
    if (
      await this.run((v) => this.api.setDesign(this.menuId(), this.designChoice(), v), 'form.saved')
    ) {
      this.designChoice.set(this.savedDesign());
    }
  }

  // ------------------------------------------------------------------ details

  protected async saveDetails(): Promise<void> {
    const name = compact(this.details.name);
    if (!name[this.settings()!.defaultLanguage]) {
      this.clientErrors.set({ menuName: { key: 'menus.error.nameRequired' } });
      return;
    }
    this.clientErrors.set({});
    const description = compact(this.details.description);
    await this.run((v) => this.api.updateHeader(this.menuId(), name, description, v), 'form.saved');
  }

  protected async setStatus(status: 'draft' | 'archived'): Promise<void> {
    await this.run(
      (v) => this.api.setStatus(this.menuId(), status, v),
      status === 'archived' ? 'menu.archivedDone' : 'menu.restoredDone',
    );
  }

  // ------------------------------------------------------------------ publishing

  /** Item names for the publishing panel's list of problems. */
  protected readonly nameOfItem = (id: string): string => this.itemName(id);
  protected readonly nameOfLocation = (id: string): string => this.locationName(id);

  /** Edits on the other tabs that aren't in the draft yet, so a publish wouldn't include them. */
  protected hasUnsavedEdits(): boolean {
    const draft = this.draft();
    if (!draft || this.readOnly()) {
      return false;
    }
    const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);
    return !(
      same([...this.locationSelection].sort(), [...draft.locationIds].sort()) &&
      same(this.scheduleForm, toScheduleForm(draft.schedule)) &&
      !this.designChanged() &&
      this.languages().every(
        (tag) =>
          (this.details.name[tag] ?? '') === (draft.name[tag] ?? '') &&
          (this.details.description[tag] ?? '') === (draft.description[tag] ?? ''),
      )
    );
  }

  /** After a publish: takes over only the flag, and only for the version on screen. */
  protected onDraftRead(read: MenuDraft): void {
    this.draft.update((draft) =>
      draft?.draftVersion === read.draftVersion
        ? { ...draft, hasUnpublishedChanges: read.hasUnpublishedChanges }
        : draft,
    );
  }

  // ------------------------------------------------------------------ loading and saving

  /** Conflict: load the latest version (the person chose to discard their unsaved edits). */
  protected async reloadLatest(): Promise<void> {
    this.busy.set(true);
    try {
      await this.loadCatalog();
      this.load(await this.api.get(this.menuId()));
      this.notice.set(null);
    } catch {
      this.notice.set({ kind: 'error', text: this.i18n.t('error.generic') });
    } finally {
      this.busy.set(false);
    }
  }

  /** Runs one change with the current draft version; true when it was saved. */
  private async run(
    change: (draftVersion: number) => Promise<MenuResult>,
    successKey?: string,
  ): Promise<boolean> {
    const draft = this.draft();
    if (!draft || this.busy()) {
      return false;
    }
    this.busy.set(true);
    this.notice.set(null);
    const result = await change(draft.draftVersion);
    this.busy.set(false);
    switch (result.kind) {
      case 'saved':
        this.draft.set(result.value);
        this.conflict.set(false);
        if (successKey) {
          this.notice.set({ kind: 'success', text: this.i18n.t(successKey) });
        }
        await this.loadThumbs();
        return true;
      case 'conflict':
        this.conflict.set(true);
        return false;
      case 'invalid':
        this.notice.set({ kind: 'error', text: this.invalidText(result.errors) });
        return false;
      case 'forbidden':
        this.notice.set({ kind: 'error', text: this.i18n.t('error.forbidden') });
        return false;
      case 'not-found':
        this.loadState.set('not-found');
        return false;
      case 'menu-live':
        this.notice.set({ kind: 'error', text: this.i18n.t('menu.error.live') });
        return false;
      case 'publishing':
        this.notice.set({ kind: 'error', text: this.i18n.t('menu.error.publishing') });
        return false;
      default:
        this.notice.set({ kind: 'error', text: this.i18n.t('error.generic') });
        return false;
    }
  }

  /** The API's field messages are English; other languages get a general text. */
  private invalidText(errors: FieldErrors): string {
    const first = Object.values(errors)[0]?.[0];
    return this.i18n.lang() === 'en' && first ? first : this.i18n.t('menu.error.rejected');
  }

  private load(draft: MenuDraft): void {
    this.draft.set(draft);
    this.conflict.set(false);
    this.clientErrors.set({});
    this.locationSelection = [...draft.locationIds];
    this.scheduleForm = toScheduleForm(draft.schedule);
    this.designChoice.set(savedChoice(draft));
    this.details = {
      name: { ...emptyText(this.languages()), ...draft.name },
      description: { ...emptyText(this.languages()), ...draft.description },
    };
    this.editingSection.set(null);
    this.openPlacement.set(null);
    this.loadState.set('ready');
    void this.loadThumbs();
  }

  /** All catalog items (active and archived): placements may point at archived ones. */
  private async loadCatalog(): Promise<void> {
    const all: Record<string, CatalogItem> = {};
    for (const status of ['active', 'archived'] as CatalogStatus[]) {
      let cursor: string | null = null;
      do {
        const page = await this.catalog.listItems(status, cursor, 100);
        for (const item of page.items) {
          all[item.id] = item;
        }
        cursor = page.nextCursor;
      } while (cursor);
    }
    this.items.set(all);
  }

  private async loadThumbs(): Promise<void> {
    const draft = this.draft();
    if (!draft) {
      return;
    }
    const known = this.thumbs();
    const ids = new Set<string>();
    for (const section of draft.sections) {
      for (const placement of section.items) {
        const assetId = this.items()[placement.itemId]?.imageAssetId;
        if (assetId && !(assetId in known)) {
          ids.add(assetId);
        }
      }
    }
    await Promise.all(
      [...ids].map(async (id) => {
        let url: string | null = null;
        try {
          const asset = await this.media.get(id);
          url = asset !== 'missing' && asset.status === 'ready' ? renditionUrl(asset, 120) : null;
        } catch {
          url = null;
        }
        this.thumbs.update((current) => ({ ...current, [id]: url }));
      }),
    );
  }

  protected thumb(itemId: string): string | null {
    const assetId = this.items()[itemId]?.imageAssetId;
    return assetId ? (this.thumbs()[assetId] ?? null) : null;
  }
}

function placementKey(sectionId: string, itemId: string): string {
  return `${sectionId}:${itemId}`;
}

/** Upper or lower half of the element under the pointer. */
function half(event: DragEvent): 'before' | 'after' {
  const rect = (event.currentTarget as HTMLElement).getBoundingClientRect();
  return event.clientY < rect.top + rect.height / 2 ? 'before' : 'after';
}

/** Compares two choices whatever the order of their options. */
function designText(design: DesignChoice | null): string {
  return JSON.stringify(
    design && [design.template, design.typography, Object.entries(design.options).sort()],
  );
}
