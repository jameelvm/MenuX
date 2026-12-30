import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { I18n, TranslatePipe } from '../../core/i18n';
import {
  CleanupCount,
  CleanupSettings,
  PlatformApi,
  PlatformRefusal,
  PlatformResult,
} from '../../core/platform';
import { Icon } from '../../shared/icon';
import { formatDateTime, isolate } from '../menus/publish-text';

/**
 * Super Admin: how old a menu version must be before it is cleaned up, and on or off (D8-10). Saving
 * something that cleans up more is confirmed in the page, with what it would do.
 */
@Component({
  selector: 'adm-version-cleanup',
  imports: [Icon, TranslatePipe],
  templateUrl: './version-cleanup.html',
})
export class VersionCleanup implements OnInit {
  private readonly api = inject(PlatformApi);
  private readonly i18n = inject(I18n);

  protected readonly settings = signal<CleanupSettings | null>(null);
  protected readonly enabled = signal(true);
  protected readonly ageText = signal('');
  protected readonly confirming = signal(false);
  protected readonly busy = signal(false);
  protected readonly saved = signal(false);
  protected readonly problem = signal<Exclude<PlatformRefusal, 'reason'> | null>(null);

  /** The typed age, or null if it isn't allowed. */
  protected readonly age = computed(() => {
    const limits = this.settings();
    const text = this.ageText().trim();
    const age = /^\d{1,3}$/.test(text) ? Number(text) : NaN;
    return limits && age >= limits.minAgeMonths && age <= limits.maxAgeMonths ? age : null;
  });
  protected readonly changed = computed(() => {
    const now = this.settings();
    return !!now && (now.enabled !== this.enabled() || now.ageMonths !== this.age());
  });
  /** What the saved settings and the typed ones clean up, as counted by the last daily check. */
  protected readonly before = computed(() => {
    const now = this.settings();
    return now ? this.count(now.enabled, now.ageMonths) : null;
  });
  protected readonly after = computed(() => {
    const age = this.age();
    return age === null ? null : this.count(this.enabled(), age);
  });

  ngOnInit(): Promise<void> {
    return this.load();
  }

  protected async load(): Promise<void> {
    this.problem.set(null);
    const result = await this.api.versionCleanup();
    this.apply(result);
    if (result.kind === 'done') {
      this.reset();
    }
  }

  protected setAge(text: string): void {
    this.ageText.set(text);
    this.touched();
  }

  protected step(by: number): void {
    const limits = this.settings()!;
    const next = (this.age() ?? limits.ageMonths) + by;
    this.setAge(String(Math.min(limits.maxAgeMonths, Math.max(limits.minAgeMonths, next))));
  }

  protected setEnabled(enabled: boolean): void {
    this.enabled.set(enabled);
    this.touched();
  }

  protected reset(): void {
    const now = this.settings()!;
    this.enabled.set(now.enabled);
    this.ageText.set(String(now.ageMonths));
    this.confirming.set(false);
  }

  /** Cleaning up later, or not at all, loses nothing; everything else is confirmed first. */
  protected async submit(): Promise<void> {
    const now = this.settings();
    const age = this.age();
    if (!now || age === null || !this.changed()) {
      return;
    }
    if (this.enabled() && (!now.enabled || age < now.ageMonths) && !this.confirming()) {
      this.confirming.set(true);
      return;
    }
    await this.save(now, age);
  }

  protected date(iso: string): string {
    return formatDateTime(iso, this.i18n.lang());
  }

  protected person(name: string | null): string {
    return name ? isolate(name) : this.i18n.t('platform.unknownPerson');
  }

  protected describe(enabled: boolean, ageMonths: number): string {
    return enabled
      ? this.i18n.t('cleanup.months', { count: String(ageMonths) })
      : this.i18n.t('cleanup.off');
  }

  private async save(now: CleanupSettings, ageMonths: number): Promise<void> {
    if (this.busy()) {
      return;
    }
    this.busy.set(true);
    this.problem.set(null);
    const result = await this.api.saveVersionCleanup({
      enabled: this.enabled(),
      ageMonths,
      version: now.version,
    });
    this.busy.set(false);
    this.confirming.set(false);
    this.apply(result);
    if (result.kind === 'done') {
      this.reset();
      this.saved.set(true);
    } else if (result.kind === 'changed') {
      // The typed values stay; the page shows the latest saved ones next to them.
      const latest = await this.api.versionCleanup();
      if (latest.kind === 'done') {
        this.settings.set(latest.value);
      }
    }
  }

  private touched(): void {
    this.saved.set(false);
    this.confirming.set(false);
  }

  private count(enabled: boolean, ageMonths: number): CleanupCount | null {
    if (!enabled) {
      return { ageMonths, versions: 0, businesses: 0 };
    }
    return this.settings()?.counts.find((c) => c.ageMonths === ageMonths) ?? null;
  }

  private apply(result: PlatformResult<CleanupSettings>): void {
    if (result.kind === 'done') {
      this.settings.set(result.value);
    } else {
      this.problem.set(result.kind === 'reason' ? 'failed' : result.kind);
    }
  }
}
