import { Component, ElementRef, inject, input, output, signal, viewChild } from '@angular/core';
import { I18n, TranslatePipe } from '../../core/i18n';
import { QrCode, QrCodesApi } from '../../core/qr-codes';
import { MAX_QR_NAME, qrNameError, refusalText } from './qr-text';

/** Names and creates a QR code. A request without an answer is repeated with its key, so it never creates two. */
@Component({
  selector: 'adm-qr-create-dialog',
  imports: [TranslatePipe],
  template: `
    <dialog
      #dialog
      class="dialog"
      aria-labelledby="qr-create-title"
      (cancel)="busy() && $event.preventDefault()"
    >
      <form class="stack" (submit)="$event.preventDefault(); submit()" novalidate>
        <h2 id="qr-create-title">{{ 'qr.createTitle' | t }}</h2>
        <div class="field">
          <label for="qr-name">{{ 'qr.name' | t }}</label>
          <input
            id="qr-name"
            dir="auto"
            autocomplete="off"
            autofocus
            [attr.maxlength]="maxName"
            [placeholder]="'qr.namePlaceholder' | t"
            [value]="name()"
            (input)="setName($event)"
            [disabled]="busy()"
            [attr.aria-invalid]="nameError() ? 'true' : null"
            aria-describedby="qr-name-hint qr-name-error"
          />
          <span id="qr-name-hint" class="field-hint">{{ 'qr.nameHint' | t }}</span>
          @if (nameError(); as key) {
            <p id="qr-name-error" class="field-error" role="alert">{{ key | t }}</p>
          }
        </div>
        @if (refusal(); as text) {
          <p class="notice notice-error" role="alert">{{ text }}</p>
        }
        <div class="row inline-actions">
          <button type="button" class="btn" [disabled]="busy()" (click)="close()">
            {{ 'common.cancel' | t }}
          </button>
          <button type="submit" class="btn btn-primary" [disabled]="busy()">
            {{ (busy() ? 'qr.creating' : 'qr.createAction') | t }}
          </button>
        </div>
      </form>
    </dialog>
  `,
})
export class QrCreateDialog {
  readonly locationId = input.required<string>();
  readonly created = output<QrCode>();

  private readonly api = inject(QrCodesApi);
  private readonly i18n = inject(I18n);
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');

  protected readonly maxName = MAX_QR_NAME;
  protected readonly name = signal('');
  protected readonly nameError = signal<string | null>(null);
  protected readonly refusal = signal<string | null>(null);
  protected readonly busy = signal(false);
  /** The last request that got no answer; it may have created its code. Kept when the dialog closes. */
  private unanswered: { readonly name: string; readonly key: string } | null = null;

  open(): void {
    this.name.set(this.unanswered?.name ?? '');
    this.nameError.set(null);
    this.refusal.set(null);
    this.dialog().nativeElement.showModal();
  }

  protected close(): void {
    this.dialog().nativeElement.close();
  }

  protected setName(event: Event): void {
    this.name.set((event.target as HTMLInputElement).value);
    this.nameError.set(null);
  }

  protected async submit(): Promise<void> {
    if (this.busy()) {
      return;
    }
    const error = qrNameError(this.name());
    this.nameError.set(error);
    this.refusal.set(null);
    if (error) {
      return;
    }
    const name = this.name().trim();
    const key = this.unanswered?.name === name ? this.unanswered.key : crypto.randomUUID();
    this.busy.set(true);
    const result = await this.api.create(this.locationId(), name, key);
    this.busy.set(false);
    this.unanswered = result.kind === 'unknown' ? { name, key } : null;
    if (result.kind === 'done') {
      this.close();
      this.created.emit(result.value);
    } else if (result.kind === 'invalid') {
      this.nameError.set('qr.error.name');
    } else {
      this.refusal.set(
        result.kind === 'unknown'
          ? this.i18n.t('qr.createUnknown')
          : refusalText(result, this.i18n),
      );
    }
  }
}
