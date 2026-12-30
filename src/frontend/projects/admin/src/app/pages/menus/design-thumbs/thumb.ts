import { Directive, input } from '@angular/core';

/** The small drawing of one design in the gallery, in the colours of a palette. Each design has a file of its own here. */
@Directive()
export abstract class Thumb {
  readonly colors = input.required<Readonly<Record<string, string>>>();
}
