import {
  Component,
  DestroyRef,
  ElementRef,
  OnInit,
  computed,
  effect,
  inject,
  input,
  model,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { MediaApi } from '../../core/media';
import { Money, formatMoney } from '../../core/money';
import { TranslatePipe } from '../../core/i18n';
import { baseLanguage } from '../../core/localized';
import {
  DesignChoice,
  DesignTemplate,
  DesignTypography,
  MenuDraft,
  MenusApi,
} from '../../core/menus';
import { MenuPreview, PublishingApi } from '../../core/publishing';
import { Icon, IconName } from '../../shared/icon';
import { DesignThumb, OptionPicture } from './design-pictures';
import { FontSample, PaletteDots, SampleText } from './design-samples';
import { problemKey } from './publish-state';

/** The page widths a guest may have, in CSS pixels; the frame is scaled down to the space there is. */
export const PREVIEW_SIZES = {
  phone: { width: 390, height: 760 },
  tablet: { width: 820, height: 1080 },
  computer: { width: 1280, height: 860 },
} as const;
export type PreviewSize = keyof typeof PREVIEW_SIZES;

/** The two tabs beside the preview, and what the gallery shows. */
export const DESIGN_PANES = ['templates', 'style'] as const;
export const DESIGN_FILTERS = ['all', 'photos', 'text'] as const;
export const DESIGN_VIEWS = ['edit', 'preview'] as const;

/** The settings under Style, in this order, each with its icon. */
export const DESIGN_SETTINGS: Readonly<Record<string, IconName>> = {
  palette: 'design',
  typography: 'fonts',
  photos: 'photos',
  ornament: 'ornament',
  price: 'price',
};

/** The frame normally answers within a second. */
const FRAME_TIMEOUT_MS = 15_000;

/**
 * Design tab (FR-MENU-13, FR-MENU-08; doc 13 §1l): choose an approved design under Templates and its options under
 * Style, and see the draft in the real guest page beside it (on a phone:
 * one or the other, with the buttons below). Only the choice is saved, by the editor around this panel; the preview
 * stores nothing.
 */
@Component({
  selector: 'adm-design-panel',
  imports: [DesignThumb, FontSample, Icon, OptionPicture, PaletteDots, TranslatePipe],
  templateUrl: './design-panel.html',
})
export class DesignPanel implements OnInit {
  readonly menu = input.required<MenuDraft>();
  readonly choice = model.required<DesignChoice | null>();
  readonly readOnly = input(false);
  readonly busy = input(false);
  readonly changed = input(false);
  readonly saved = output();
  /** Back to the design that is saved. */
  readonly undone = output();

  private readonly menus = inject(MenusApi);
  private readonly publishing = inject(PublishingApi);
  private readonly media = inject(MediaApi);

  protected readonly sizes = Object.keys(PREVIEW_SIZES) as PreviewSize[];
  protected readonly designs = signal<readonly DesignTemplate[] | null>(null);
  protected readonly designsFailed = signal(false);
  protected readonly panes = DESIGN_PANES;
  protected readonly filters = DESIGN_FILTERS;
  protected readonly views = DESIGN_VIEWS;
  protected readonly pane = signal<(typeof DESIGN_PANES)[number]>('templates');
  protected readonly filter = signal<(typeof DESIGN_FILTERS)[number]>('all');
  /** Phones and tablets show one side at a time. */
  protected readonly view = signal<(typeof DESIGN_VIEWS)[number]>('edit');
  protected readonly size = signal<PreviewSize>('phone');
  protected readonly state = signal<'loading' | 'ready' | 'failed'>('loading');
  protected readonly problems = signal<MenuPreview['problems']>([]);
  protected readonly problemKey = problemKey;

  protected readonly selected = computed(
    () => this.designs()?.find((d) => d.template === this.choice()?.template) ?? null,
  );
  /** The standard look (null) first; it shows food photos. A withdrawn design only for a menu saved with it. */
  protected readonly looks = computed(() => [
    null,
    ...(this.designs() ?? []).filter(
      (d) => d.offered || d.template === this.menu().design?.template,
    ),
  ]);
  protected readonly shown = computed(() => {
    const filter = this.filter();
    return this.looks().filter(
      (look) => filter === 'all' || (filter === 'text') === (look?.kind === 'classic'),
    );
  });
  /** One row per setting the design really has; one is open at a time. */
  protected readonly settings = computed(() => {
    const design = this.selected();
    return Object.entries(DESIGN_SETTINGS).flatMap(([key, icon]) => {
      const values =
        key === 'typography' ? [] : (design?.options.find((o) => o.key === key)?.values ?? []);
      return values.length > 0 || (key === 'typography' && design?.typographies.length)
        ? [{ key, icon, values }]
        : [];
    });
  });
  protected readonly setting = signal<string | null>(null);
  /** A menu saved without fonts has the design's own. */
  protected readonly font = computed(() => {
    const fonts = this.selected()?.typographies;
    const chosen = this.choice()?.typography;
    return fonts?.find((f) => (chosen ? f.key === chosen : f.isOwn)) ?? null;
  });
  /** The menu's name and its first dish with a price, in English and Arabic as far as the menu has them. */
  protected readonly samples = computed<readonly SampleText[]>(() => {
    const menu = this.content()?.snapshot;
    const dish = menu?.sections.flatMap((s) => s.items).find((i) => i.price);
    const languages = Object.keys(menu?.name ?? {}).filter((tag) => menu!.name[tag]);
    const pick = (arabic: boolean) =>
      languages.find((tag) => (baseLanguage(tag) === 'ar') === arabic);
    return [false, true].flatMap((arabic) => {
      const tag = pick(arabic);
      return tag
        ? [
            {
              arabic,
              title: menu!.name[tag],
              dish: dish?.name[tag] ?? '',
              price: dish ? priceText(dish.price!, arabic ? 'ar' : 'en') : '',
            },
          ]
        : [];
    });
  });
  protected readonly customized = computed(() => {
    const options = this.choice()?.options;
    const design = this.selected();
    return (
      !!design &&
      (design.options.some((o) => options?.[o.key] !== o.values[0]) ||
        this.font() !== design.typographies[0])
    );
  });

  private readonly choices = viewChild<ElementRef<HTMLElement>>('choices');
  private readonly body = viewChild<ElementRef<HTMLElement>>('body');
  /** Options of designs looked at before, so that looking around loses nothing. */
  private readonly remembered = new Map<string, DesignChoice>();
  private readonly frame = viewChild<ElementRef<HTMLIFrameElement>>('frame');
  private readonly stage = viewChild<ElementRef<HTMLElement>>('stage');
  private readonly space = signal(0);
  protected readonly box = computed(() => {
    const { width, height } = PREVIEW_SIZES[this.size()];
    const scale = Math.min(1, (this.space() || width) / width);
    return { width, height, scale, shownWidth: width * scale, shownHeight: height * scale };
  });

  private readonly content = signal<MenuPreview | null>(null);
  private photos: Readonly<Record<string, string>> = {};
  private frameReady = false;
  private topWanted = false;
  private timer?: ReturnType<typeof setTimeout>;
  /** Only the newest choice may change the preview. */
  private request = 0;

  constructor() {
    const destroy = inject(DestroyRef);
    const listen = (event: MessageEvent) => this.onMessage(event);
    window.addEventListener('message', listen);
    this.waitForFrame();
    destroy.onDestroy(() => {
      window.removeEventListener('message', listen);
      clearTimeout(this.timer);
    });

    effect(() => void this.refresh(this.menu(), this.choice()));
    effect((onCleanup) => {
      const stage = this.stage()?.nativeElement;
      if (stage && 'ResizeObserver' in window) {
        const observer = new ResizeObserver(([entry]) => this.space.set(entry.contentRect.width));
        observer.observe(stage);
        onCleanup(() => observer.disconnect());
      }
    });
  }

  ngOnInit(): void {
    void this.loadDesigns();
  }

  protected async loadDesigns(): Promise<void> {
    this.designsFailed.set(false);
    try {
      this.designs.set(await this.menus.designs());
    } catch {
      this.designsFailed.set(true);
    }
  }

  protected pick(design: DesignTemplate | null): void {
    const before = this.choice();
    if (design?.template !== before?.template) {
      if (before) {
        this.remembered.set(before.template, before);
      }
      this.choice.set(design && (this.remembered.get(design.template) ?? defaultsOf(design)));
    }
  }

  /** The next or previous template, round and round. */
  protected flip(step: 1 | -1): void {
    const looks = this.looks();
    const at = looks.findIndex((look) => look?.template === this.choice()?.template);
    this.pick(looks[(at + step + looks.length) % looks.length]);
  }

  protected reset(): void {
    const design = this.selected();
    if (design) {
      this.choice.set(defaultsOf(design));
    }
  }

  protected undo(): void {
    this.remembered.clear();
    this.undone.emit();
  }

  /** Opens a tab from its beginning, also from the button at the end of a long gallery. */
  protected open(pane: (typeof DESIGN_PANES)[number]): void {
    this.pane.set(pane);
    const body = this.body()?.nativeElement;
    if (body) {
      body.scrollTop = 0;
    }
    const choices = this.choices()?.nativeElement;
    if (choices && choices.getBoundingClientRect().top < 0) {
      choices.scrollIntoView();
    }
  }

  protected nameOf(design: DesignTemplate | null): string {
    return `design.${design?.template ?? 'standard'}.name`;
  }

  protected set(option: string, value: string): void {
    const choice = this.choice();
    if (choice) {
      if (option === 'ornament') {
        this.showTop();
      }
      this.choice.set({ ...choice, options: { ...choice.options, [option]: value } });
    }
  }

  protected toggle(setting: string): void {
    this.setting.update((open) => (open === setting ? null : setting));
  }

  protected paletteOf(design: DesignTemplate, key: string | undefined) {
    return design.palettes.find((p) => p.key === key)?.colors ?? {};
  }

  protected setFont(font: DesignTypography): void {
    const choice = this.choice();
    if (choice && font !== this.font()) {
      this.choice.set({ ...choice, typography: font.key });
    }
  }

  protected show(view: (typeof DESIGN_VIEWS)[number]): void {
    this.view.set(view);
    if (this.topWanted) {
      // A hidden frame (phones) can't scroll: once it is on the page.
      setTimeout(() => this.showTop());
    }
  }

  /** The decoration stands at the top of the menu: further down, a choice would seem to change nothing. */
  private showTop(): void {
    const frame = this.frame()?.nativeElement;
    this.topWanted = !frame?.offsetParent;
    if (!this.topWanted) {
      frame?.contentWindow?.scrollTo({ top: 0, behavior: 'instant' });
    }
  }

  protected retry(): void {
    if (!this.frameReady) {
      this.waitForFrame();
      this.frame()?.nativeElement.contentWindow?.location.reload();
    }
    void this.refresh(this.menu(), this.choice());
  }

  private waitForFrame(): void {
    clearTimeout(this.timer);
    this.timer = setTimeout(() => {
      if (!this.frameReady) {
        this.state.set('failed');
      }
    }, FRAME_TIMEOUT_MS);
  }

  private async refresh(menu: MenuDraft, choice: DesignChoice | null): Promise<void> {
    const request = ++this.request;
    this.state.set('loading');
    try {
      const content = await this.publishing.preview(menu.id, choice);
      const photos =
        content.snapshot.design?.kind === 'classic' ? {} : await this.photosOf(content);
      if (request === this.request) {
        this.content.set(content);
        this.photos = photos;
        this.problems.set(content.problems);
        this.send();
      }
    } catch {
      if (request === this.request) {
        this.state.set('failed');
      }
    }
  }

  /** Short-lived addresses of the menu's photos; one that can't be read is simply left out. */
  private async photosOf(content: MenuPreview): Promise<Record<string, string>> {
    const ids = content.snapshot.sections.flatMap((s) =>
      s.items.flatMap((i) => i.image?.assetId ?? []),
    );
    const found = await Promise.all(
      [...new Set(ids)].map(async (id) => {
        const asset = await this.media.get(id).catch(() => 'missing' as const);
        return asset === 'missing'
          ? []
          : asset.renditions.flatMap((r) => (r.url ? [[`${id}/${r.width}`, r.url] as const] : []));
      }),
    );
    return Object.fromEntries(found.flat());
  }

  private onMessage(event: MessageEvent): void {
    const frame = this.frame()?.nativeElement.contentWindow;
    if (
      event.origin === location.origin &&
      event.source === frame &&
      event.data?.type === 'menux-preview-ready'
    ) {
      this.frameReady = true;
      this.send();
    }
  }

  private send(): void {
    const content = this.content();
    if (this.frameReady && content) {
      const { tenantId, snapshotKey, manifest, snapshot } = content;
      this.frame()?.nativeElement.contentWindow?.postMessage(
        {
          type: 'menux-preview',
          content: { tenantId, snapshotKey, manifest, snapshot, photos: this.photos },
        },
        location.origin,
      );
      this.state.set('ready');
    }
  }
}

function defaultsOf(design: DesignTemplate): DesignChoice {
  return {
    template: design.template,
    options: Object.fromEntries(design.options.map((o) => [o.key, o.values[0]])),
    typography: design.typographies[0]?.key ?? null,
  };
}

function priceText(price: Money, lang: string): string {
  const digits = new Intl.NumberFormat('en', { style: 'currency', currency: price.currency });
  return formatMoney(price, digits.resolvedOptions().maximumFractionDigits ?? 2, lang);
}
