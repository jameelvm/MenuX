import { isDevMode } from '@angular/core';

/** A link shown in the footer; `key` is a dictionary key for the link text. */
export interface FooterLink {
  readonly key: string;
  readonly href: string;
}

/**
 * Build facts shown in the footer.
 *
 * - `version`: null until releases are versioned (the AWS-phase pipeline sets it); hidden while null.
 * - `environmentKey`: dictionary key for the environment label; development builds say so, other builds
 *   show nothing until the deployment configuration names the environment.
 * - `links`: privacy, terms and help links are added once the legal items (L1-L7) and a support channel are
 *   decided. Empty on purpose: no invented legal pages or support addresses.
 */
export const BUILD_INFO = {
  version: null as string | null,
  environmentKey: isDevMode() ? 'footer.environment.local' : null,
  links: [] as readonly FooterLink[],
};
