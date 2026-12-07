import { Component } from '@angular/core';
import { BUILD_INFO } from '../core/build-info';
import { TranslatePipe } from '../core/i18n';

/** Slim page footer: product, version and environment, copyright, and (once decided) legal and help links. */
@Component({
  selector: 'adm-footer',
  imports: [TranslatePipe],
  template: `
    <footer class="footer">
      <div class="footer-inner">
        <span class="footer-meta">
          <span lang="en" dir="ltr">{{ 'app.name' | t }}</span>
          @if (build.version) {
            <span dir="ltr">{{ build.version }}</span>
          }
          @if (build.environmentKey) {
            <span class="chip footer-env">{{ build.environmentKey | t }}</span>
          }
        </span>
        @if (build.links.length) {
          <nav class="footer-links" [attr.aria-label]="'a11y.footerNav' | t">
            @for (link of build.links; track link.href) {
              <a [href]="link.href">{{ link.key | t }}</a>
            }
          </nav>
        }
        <span class="footer-copy" dir="ltr">{{ 'footer.copyright' | t: { year: year } }}</span>
      </div>
    </footer>
  `,
})
export class AppFooter {
  protected readonly build = BUILD_INFO;
  protected readonly year = String(new Date().getFullYear());
}
