import { Component, effect, inject, model, signal, untracked } from '@angular/core';
import { I18n, TranslatePipe } from '../../core/i18n';
import {
  AssetLookup,
  MediaApi,
  MediaAsset,
  UPLOAD_TYPES,
  UploadError,
  renditionUrl,
} from '../../core/media';

type PhotoState =
  | { readonly kind: 'none' }
  | { readonly kind: 'loading' }
  | { readonly kind: 'uploading'; readonly percent: number }
  | { readonly kind: 'processing' }
  | { readonly kind: 'ready'; readonly asset: MediaAsset }
  | { readonly kind: 'missing' }
  | { readonly kind: 'rejected'; readonly reason: string }
  | { readonly kind: 'error'; readonly key: string };

/**
 * Item photo: upload (presigned, with progress), processing, ready preview, and the missing-image state
 * (doc 07 §3.5, option A: a deleted image leaves the reference; the editor shows "Image missing" and offers
 * a replacement). Two-way binds the asset ID; the item is saved by the editor.
 */
@Component({
  selector: 'adm-photo-field',
  imports: [TranslatePipe],
  template: `
    @switch (state().kind) {
      @case ('ready') {
        <div class="photo-ready">
          <img class="photo-preview" [src]="previewUrl()" alt="" />
          <div class="stack-tight">
            <span class="chip chip-success chip-dot">{{ 'photo.ready' | t }}</span>
            <div class="row">
              <label class="btn btn-small">
                {{ 'photo.replace' | t }}
                <input
                  type="file"
                  class="visually-hidden"
                  [accept]="accept"
                  (change)="picked($event)"
                />
              </label>
              <button type="button" class="btn btn-small btn-quiet" (click)="remove()">
                {{ 'photo.remove' | t }}
              </button>
            </div>
          </div>
        </div>
      }
      @case ('uploading') {
        <div class="photo-progress" role="status">
          <span>{{ 'photo.uploading' | t: { percent: '' + percent() } }}</span>
          <progress max="100" [value]="percent()"></progress>
        </div>
      }
      @case ('processing') {
        <div class="photo-progress" role="status">
          <span>{{ 'photo.processing' | t }}</span>
          <progress></progress>
        </div>
      }
      @case ('loading') {
        <p class="muted" role="status">{{ 'common.loading' | t }}</p>
      }
      @default {
        @if (state().kind === 'missing') {
          <div class="notice notice-warning photo-notice" role="status">
            <div class="stack-tight">
              <strong>{{ 'photo.missing.title' | t }}</strong>
              <span>{{ 'photo.missing.text' | t }}</span>
              <div>
                <button type="button" class="btn btn-small" (click)="remove()">
                  {{ 'photo.remove' | t }}
                </button>
              </div>
            </div>
          </div>
        }
        @if (message(); as text) {
          <p class="notice notice-error photo-notice" role="alert">
            {{ text | t: messageParams() }}
          </p>
        }
        <label
          class="dropzone"
          [class.dropzone-active]="dragging()"
          (dragover)="$event.preventDefault(); dragging.set(true)"
          (dragleave)="dragging.set(false)"
          (drop)="dropped($event)"
        >
          <span class="tile-icon" aria-hidden="true">
            <svg
              class="icon"
              viewBox="0 0 24 24"
              fill="none"
              stroke="currentColor"
              stroke-width="1.8"
              stroke-linecap="round"
              stroke-linejoin="round"
            >
              <path d="M12 16V4" />
              <path d="M7 9l5-5 5 5" />
              <path d="M4 16v3a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1v-3" />
            </svg>
          </span>
          <span class="stack-tight">
            <strong>{{ 'photo.upload' | t }}</strong>
            <span class="muted small">{{ 'photo.hint' | t }}</span>
          </span>
          <input type="file" class="visually-hidden" [accept]="accept" (change)="picked($event)" />
        </label>
      }
    }
  `,
})
export class PhotoField {
  /** The item's image asset ID (null = no photo). */
  readonly assetId = model<string | null>(null);

  private readonly media = inject(MediaApi);
  private readonly i18n = inject(I18n);
  protected readonly accept = UPLOAD_TYPES.join(',');
  protected readonly state = signal<PhotoState>({ kind: 'none' });
  protected readonly dragging = signal(false);
  /** Set while this component itself changes the ID, so the effect doesn't look it up again. */
  private settingId: string | null | undefined;

  constructor() {
    effect(() => {
      const id = this.assetId();
      untracked(() => {
        if (this.settingId !== undefined && this.settingId === id) {
          this.settingId = undefined;
          return;
        }
        void this.lookUp(id);
      });
    });
  }

  protected percent(): number {
    const state = this.state();
    return state.kind === 'uploading' ? state.percent : 0;
  }

  protected previewUrl(): string | null {
    const state = this.state();
    return state.kind === 'ready' ? renditionUrl(state.asset, 400) : null;
  }

  protected message(): string | null {
    const state = this.state();
    if (state.kind === 'error') {
      return state.key;
    }
    return state.kind === 'rejected' ? 'photo.rejected' : null;
  }

  protected messageParams(): Record<string, string> {
    const state = this.state();
    return state.kind === 'rejected' ? { reason: this.i18n.t(rejectText(state.reason)) } : {};
  }

  protected picked(event: Event): void {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    if (file) {
      void this.upload(file);
    }
  }

  protected dropped(event: DragEvent): void {
    event.preventDefault();
    this.dragging.set(false);
    const file = event.dataTransfer?.files?.[0];
    if (file) {
      void this.upload(file);
    }
  }

  protected remove(): void {
    this.setId(null);
    this.state.set({ kind: 'none' });
  }

  private async lookUp(id: string | null): Promise<void> {
    if (!id) {
      this.state.set({ kind: 'none' });
      return;
    }
    this.state.set({ kind: 'loading' });
    try {
      this.show(await this.media.get(id));
    } catch {
      this.state.set({ kind: 'error', key: 'error.generic' });
    }
  }

  private show(lookup: AssetLookup): void {
    if (lookup === 'missing') {
      this.state.set({ kind: 'missing' });
    } else if (lookup.status === 'ready') {
      this.state.set({ kind: 'ready', asset: lookup });
    } else if (lookup.status === 'rejected') {
      this.state.set({ kind: 'rejected', reason: lookup.rejectReason ?? '' });
    } else {
      this.state.set({ kind: 'processing' });
    }
  }

  private async upload(file: File): Promise<void> {
    this.state.set({ kind: 'uploading', percent: 0 });
    try {
      const asset = await this.media.upload(file, (fraction) =>
        this.state.set({ kind: 'uploading', percent: Math.round(fraction * 100) }),
      );
      this.state.set({ kind: 'processing' });
      const result = await this.media.waitUntilProcessed(asset.id);
      if (result !== 'missing' && result.status === 'ready') {
        this.setId(result.id);
        this.state.set({ kind: 'ready', asset: result });
      } else if (result !== 'missing' && result.status === 'rejected') {
        this.state.set({ kind: 'rejected', reason: result.rejectReason ?? '' });
      } else {
        this.state.set({ kind: 'error', key: 'photo.error.slow' });
      }
    } catch (error) {
      const reason = error instanceof UploadError ? error.reason : 'upload';
      this.state.set({ kind: 'error', key: `photo.error.${reason}` });
    }
  }

  private setId(id: string | null): void {
    this.settingId = id;
    this.assetId.set(id);
  }
}

/** Dictionary key for a processing reject reason (unknown reasons fall back to a generic text). */
function rejectText(reason: string): string {
  const known = [
    'too_large',
    'unsupported_type',
    'type_mismatch',
    'undecodable',
    'too_many_pixels',
    'processing_failed',
  ];
  return known.includes(reason) ? `photo.reason.${reason}` : 'photo.reason.other';
}
