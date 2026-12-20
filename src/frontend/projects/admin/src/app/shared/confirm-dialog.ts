import { Component, ElementRef, input, output, viewChild } from '@angular/core';
import { TranslatePipe } from '../core/i18n';

let nextId = 0;

/**
 * In-page confirmation; the text is the projected content. Uses the native modal <dialog>: focus stays inside
 * and starts on Cancel, Escape cancels, and focus returns to the opener when it closes.
 */
@Component({
  selector: 'adm-confirm-dialog',
  imports: [TranslatePipe],
  template: `
    <dialog #dialog class="dialog" [attr.aria-labelledby]="titleId">
      <form method="dialog" class="stack">
        <h2 [id]="titleId">{{ title() }}</h2>
        <ng-content />
        <div class="row inline-actions">
          <button type="submit" class="btn" value="cancel" autofocus>
            {{ 'common.cancel' | t }}
          </button>
          <button
            type="button"
            class="btn confirm-button"
            [class.btn-danger]="danger()"
            [class.btn-primary]="!danger()"
            (click)="confirm()"
          >
            {{ action() }}
          </button>
        </div>
      </form>
    </dialog>
  `,
})
export class ConfirmDialog {
  readonly title = input.required<string>();
  readonly action = input.required<string>();
  readonly danger = input(false);
  readonly confirmed = output<void>();

  protected readonly titleId = `confirm-title-${nextId++}`;
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');

  open(): void {
    this.dialog().nativeElement.showModal();
  }

  protected confirm(): void {
    const dialog = this.dialog().nativeElement;
    if (dialog.open) {
      dialog.close(); // a second click on the closing dialog confirms nothing
      this.confirmed.emit();
    }
  }
}
