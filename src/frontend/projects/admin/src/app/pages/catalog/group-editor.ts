import { Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { Access } from '../../core/access';
import {
  CatalogApi,
  CatalogSettings,
  FieldErrors,
  ModifierGroup,
  SaveResult,
} from '../../core/catalog';
import { I18n, TranslatePipe } from '../../core/i18n';
import { directionOf, languageName } from '../../core/localized';
import { GroupForm, MAX_OPTIONS, newOption, toGroupForm, toGroupRequest } from './group-form';
import { groupRule } from './group-rule';
import { ClientError, MAX_NAME } from './item-form';

/**
 * Create or edit a modifier group: name per language, options with a price change, and the selection
 * rule (min/max). Same save and conflict behaviour as the item editor (T9 option A).
 */
@Component({
  selector: 'adm-group-editor',
  imports: [FormsModule, RouterLink, TranslatePipe],
  templateUrl: './group-editor.html',
})
export class GroupEditor implements OnInit {
  /** Route parameter; absent on /modifier-groups/new. */
  readonly groupId = input<string>();

  private readonly access = inject(Access);
  /** Without it the form is only shown; the API refuses changes anyway. */
  protected readonly canEdit = computed(() => this.access.can('catalog.edit'));
  private readonly catalog = inject(CatalogApi);
  private readonly router = inject(Router);
  protected readonly i18n = inject(I18n);

  protected readonly maxName = MAX_NAME;
  protected readonly maxOptions = MAX_OPTIONS;
  protected readonly settings = signal<CatalogSettings | null>(null);
  protected readonly group = signal<ModifierGroup | null>(null);
  protected form: GroupForm | null = null;

  protected readonly loadState = signal<'loading' | 'ready' | 'not-found' | 'failed'>('loading');
  protected readonly busy = signal(false);
  protected readonly notice = signal<{ kind: 'error' | 'success'; key: string } | null>(null);
  protected readonly conflict = signal(false);
  protected readonly clientErrors = signal<Readonly<Record<string, ClientError>>>({});
  protected readonly serverErrors = signal<FieldErrors>({});

  protected readonly isNew = computed(() => !this.groupId());
  protected readonly languages = computed(() => {
    const settings = this.settings();
    return settings
      ? [
          settings.defaultLanguage,
          ...settings.supportedLanguages.filter((t) => t !== settings.defaultLanguage),
        ]
      : [];
  });

  async ngOnInit(): Promise<void> {
    try {
      const settings = await this.catalog.settings();
      this.settings.set(settings);
      const id = this.groupId();
      this.load(id ? await this.catalog.getGroup(id) : null, settings);
    } catch (error) {
      this.loadState.set((error as { status?: number })?.status === 404 ? 'not-found' : 'failed');
    }
  }

  protected languageLabel(tag: string): string {
    return languageName(tag, this.i18n.lang());
  }

  protected dir(tag: string): string {
    return directionOf(tag);
  }

  protected rulePreview(): string {
    const form = this.form;
    return form ? groupRule(form, this.i18n) : '';
  }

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

  protected addOption(): void {
    if (this.form && this.form.options.length < MAX_OPTIONS) {
      this.form.options.push(newOption(this.languages()));
    }
  }

  protected removeOption(index: number): void {
    const form = this.form!;
    form.options.splice(index, 1);
    // Keep the rule possible: at most as many choices as there are options.
    form.maxSelections = Math.max(1, Math.min(form.maxSelections, form.options.length));
    form.minSelections = Math.min(form.minSelections, form.maxSelections);
  }

  /** "Required" toggle: required means at least one choice. */
  protected setRequired(required: boolean): void {
    const form = this.form!;
    form.minSelections = required ? Math.max(1, form.minSelections) : 0;
    form.maxSelections = Math.max(form.maxSelections, form.minSelections);
  }

  protected async save(): Promise<void> {
    const settings = this.settings();
    const form = this.form;
    if (!settings || !form || this.busy()) {
      return;
    }
    this.notice.set(null);
    this.serverErrors.set({});
    const built = toGroupRequest(form, settings, this.group()?.version ?? null);
    if (built.errors) {
      this.clientErrors.set(built.errors);
      this.notice.set({ kind: 'error', key: 'form.checkFields' });
      return;
    }
    this.clientErrors.set({});
    this.busy.set(true);
    const id = this.groupId();
    const result = id
      ? await this.catalog.updateGroup(id, built.request)
      : await this.catalog.createGroup(built.request);
    this.busy.set(false);
    await this.handle(result, id ? 'form.saved' : 'group.created');
  }

  protected async setStatus(status: 'active' | 'archived'): Promise<void> {
    const group = this.group();
    if (!group || this.busy()) {
      return;
    }
    this.busy.set(true);
    const result = await this.catalog.setGroupStatus(group.id, status, group.version);
    this.busy.set(false);
    await this.handle(result, status === 'archived' ? 'group.archivedDone' : 'group.restoredDone');
  }

  protected async reloadLatest(): Promise<void> {
    const id = this.groupId();
    if (!id) {
      return;
    }
    this.busy.set(true);
    try {
      this.load(await this.catalog.getGroup(id), this.settings()!);
      this.notice.set(null);
    } catch {
      this.notice.set({ kind: 'error', key: 'error.generic' });
    } finally {
      this.busy.set(false);
    }
  }

  private async handle(result: SaveResult<ModifierGroup>, successKey: string): Promise<void> {
    switch (result.kind) {
      case 'saved':
        if (this.isNew()) {
          await this.router.navigate(['/modifier-groups', result.value.id], {
            state: { notice: successKey },
          });
          return;
        }
        this.load(result.value, this.settings()!);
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

  private load(group: ModifierGroup | null, settings: CatalogSettings): void {
    this.group.set(group);
    this.form = toGroupForm(group, settings);
    this.conflict.set(false);
    this.clientErrors.set({});
    this.serverErrors.set({});
    this.loadState.set('ready');
    const notice = (history.state as { notice?: string } | null)?.notice;
    if (notice && group) {
      this.notice.set({ kind: 'success', key: notice });
      history.replaceState({ ...history.state, notice: undefined }, '');
    }
  }
}
