import { Component, ElementRef, inject, input, output, viewChild } from '@angular/core';
import { I18n, TranslatePipe } from '../../core/i18n';

/**
 * In-page confirmation for deactivating a location (no browser confirm()). Uses the native modal
 * <dialog>: focus stays inside, Escape cancels, and focus returns to the opener when it closes.
 */
@Component({
  selector: 'adm-deactivate-dialog',
  imports: [TranslatePipe],
  template: `
    <dialog #dialog class="dialog" aria-labelledby="deactivate-title" (close)="closed.emit()">
      <form method="dialog" class="stack">
        <h2 id="deactivate-title">
          {{ 'locations.deactivateTitle' | t: { name: '⁨' + name() + '⁩' } }}
        </h2>
        <p>{{ 'locations.deactivateText' | t }}</p>
        <div class="row inline-actions">
          <button type="submit" class="btn" value="cancel" autofocus>
            {{ 'common.cancel' | t }}
          </button>
          <button type="button" class="btn btn-danger" (click)="confirm()">
            {{ 'locations.deactivate' | t }}
          </button>
        </div>
      </form>
    </dialog>
  `,
})
export class DeactivateDialog {
  readonly name = input.required<string>();
  readonly confirmed = output<void>();
  readonly closed = output<void>();

  protected readonly i18n = inject(I18n);
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');

  open(): void {
    this.dialog().nativeElement.showModal();
  }

  protected confirm(): void {
    this.dialog().nativeElement.close();
    this.confirmed.emit();
  }
}
