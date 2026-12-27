import {
  Component,
  DestroyRef,
  ElementRef,
  computed,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { I18n, TranslatePipe } from '../../core/i18n';
import { QrCode, QrCodesApi, QrImageFormat, QrRefusal } from '../../core/qr-codes';
import { PAPERS, Paper, QrSheet, usualPaper } from './qr-sheet';
import { isLocalAddress, qrFileName, refusalText } from './qr-text';

/** Pixels; the largest PNG the API makes, enough for a poster. An SVG scales to any size. */
const SIZES: Readonly<Record<QrImageFormat, number>> = { png: 2048, svg: 1024 };
const PREVIEW_SIZE = 1024;

/**
 * Preview, downloads and printing of one code. The print sheet lies outside the dialog and shows only on
 * paper: the QR code, the business and the location. The code's own name stays internal.
 */
@Component({
  selector: 'adm-qr-view-dialog',
  imports: [TranslatePipe],
  template: `
    <dialog #dialog class="dialog" aria-labelledby="qr-view-title" (close)="clear()">
      <div class="stack">
        <h2 id="qr-view-title">
          <bdi>{{ code()?.name }}</bdi>
        </h2>
        @if (local()) {
          <p class="notice notice-warning">{{ 'qr.testAddress' | t }}</p>
        }
        <div class="qr-preview">
          @if (imageUrl(); as url) {
            <img [src]="url" [alt]="'qr.imageAlt' | t: { name: code()?.name ?? '' }" />
          } @else if (!error()) {
            <p class="muted" role="status">{{ 'common.loading' | t }}</p>
          }
        </div>
        @if (error(); as text) {
          <div class="notice notice-error" role="alert">
            <span>{{ text }}</span>
            @if (!imageUrl()) {
              <button type="button" class="btn btn-small" (click)="load()">
                {{ 'common.retry' | t }}
              </button>
            }
          </div>
        }
        <div class="row qr-outputs qr-pdf">
          <label class="field">
            <span>{{ 'qr.paper' | t }}</span>
            <select
              #paperSelect
              [value]="paper()"
              (change)="chosenPaper.set($any(paperSelect.value))"
            >
              @for (option of papers; track option) {
                <option [value]="option" [selected]="option === paper()">
                  {{ 'qr.paper.' + option | t }}
                </option>
              }
            </select>
          </label>
          <button
            type="button"
            class="btn btn-primary"
            [disabled]="!ready()"
            (click)="download('pdf')"
          >
            {{ 'qr.downloadPdf' | t }}
          </button>
        </div>
        <div class="row qr-outputs">
          <button type="button" class="btn" [disabled]="!ready()" (click)="download('svg')">
            {{ 'qr.downloadSvg' | t }}
          </button>
          <button type="button" class="btn" [disabled]="!ready()" (click)="download('png')">
            {{ 'qr.downloadPng' | t }}
          </button>
          <button type="button" class="btn" [disabled]="!ready()" (click)="print()">
            {{ 'qr.print' | t }}
          </button>
        </div>
        <p class="field-hint">{{ 'qr.formatHint' | t }}</p>
        <div class="row inline-actions">
          <button type="button" class="btn" (click)="close()">{{ 'qr.close' | t }}</button>
        </div>
      </div>
    </dialog>

    @if (imageUrl(); as url) {
      <div class="qr-sheet" aria-hidden="true">
        <p class="qr-sheet-business" dir="auto">{{ businessName() }}</p>
        <img #sheetImage [src]="url" alt="" />
        <p class="qr-sheet-location" dir="auto">{{ locationName() }}</p>
      </div>
    }
  `,
})
export class QrViewDialog {
  readonly businessName = input.required<string>();
  readonly locationName = input.required<string>();
  readonly locationSlug = input.required<string>();
  readonly countryCode = input<string>();
  /** The code was revoked meanwhile (by someone else), so it can't be printed. */
  readonly revoked = output<QrCode>();

  private readonly api = inject(QrCodesApi);
  private readonly i18n = inject(I18n);
  private readonly sheet = inject(QrSheet);
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  private readonly sheetImage = viewChild<ElementRef<HTMLImageElement>>('sheetImage');

  protected readonly code = signal<QrCode | null>(null);
  protected readonly imageUrl = signal<string | null>(null);
  protected readonly error = signal<string | null>(null);
  private readonly downloading = signal(false);
  protected readonly ready = computed(() => this.imageUrl() !== null && !this.downloading());
  protected readonly papers = PAPERS;
  protected readonly chosenPaper = signal<Paper | null>(null);
  protected readonly paper = computed(() => this.chosenPaper() ?? usualPaper(this.countryCode()));
  protected readonly local = computed(() => {
    const code = this.code();
    return code !== null && isLocalAddress(code.url);
  });

  constructor() {
    inject(DestroyRef).onDestroy(() => this.clear());
  }

  open(code: QrCode): void {
    this.clear();
    this.code.set(code);
    this.dialog().nativeElement.showModal();
    void this.load();
  }

  protected close(): void {
    this.dialog().nativeElement.close();
    this.clear();
  }

  protected clear(): void {
    const url = this.imageUrl();
    if (url) {
      URL.revokeObjectURL(url);
    }
    this.imageUrl.set(null);
    this.error.set(null);
    this.code.set(null);
  }

  protected async load(): Promise<void> {
    const code = this.code();
    if (!code) {
      return;
    }
    this.error.set(null);
    const result = await this.api.image(code.code, 'png', PREVIEW_SIZE);
    if (this.code() !== code) {
      return; // closed, or another code was opened meanwhile
    }
    if (result.kind === 'done') {
      this.imageUrl.set(URL.createObjectURL(result.value));
    } else {
      this.refuse(code, result);
    }
  }

  protected async download(format: QrImageFormat | 'pdf'): Promise<void> {
    const code = this.code();
    if (!code || this.downloading()) {
      return;
    }
    this.downloading.set(true);
    this.error.set(null);
    const image = format === 'pdf' ? 'png' : format;
    const result = await this.api.image(code.code, image, SIZES[image]); // refused if revoked meanwhile
    const file =
      result.kind === 'done' && format === 'pdf' ? await this.makePdf(result.value) : null;
    this.downloading.set(false);
    if (this.code() !== code) {
      return;
    }
    if (result.kind !== 'done') {
      this.refuse(code, result);
      return;
    }
    if (format === 'pdf' && !file) {
      this.error.set(this.i18n.t('qr.pdfFailed'));
      return;
    }
    const url = URL.createObjectURL(file ?? result.value);
    const link = document.createElement('a');
    link.href = url;
    link.download = qrFileName(this.locationSlug(), code.name, format);
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 10_000); // after the browser has started the download
  }

  private async makePdf(qrPng: Blob): Promise<Blob | null> {
    try {
      return await this.sheet.pdf({
        qrPng,
        businessName: this.businessName(),
        locationName: this.locationName(),
        paper: this.paper(),
      });
    } catch {
      return null; // an old browser, or no memory for the pictures
    }
  }

  protected async print(): Promise<void> {
    try {
      await this.sheetImage()?.nativeElement.decode?.();
    } catch {
      // Print anyway: the preview shows the same picture.
    }
    window.print();
  }

  private refuse(code: QrCode, refusal: QrRefusal): void {
    if (refusal.kind === 'revoked') {
      this.close();
      this.revoked.emit(code);
      return;
    }
    this.error.set(refusalText(refusal, this.i18n));
  }
}
