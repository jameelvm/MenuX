import { Component, OnInit, inject, input } from '@angular/core';
import { Router } from '@angular/router';
import { TranslatePipe } from '../core/i18n';
import { Session } from '../core/session';
import { AppFooter } from '../shell/app-footer';
import { LanguageToggle } from '../shell/language-toggle';

/** Sign-in landing page; also explains a sign-in without an active MenuX account and an unreachable API. */
@Component({
  selector: 'adm-sign-in',
  imports: [TranslatePipe, LanguageToggle, AppFooter],
  host: { class: 'app-frame' },
  template: `
    <main class="auth">
      <div class="auth-card">
        <div class="auth-top">
          <span class="brand">
            <span class="brand-mark" aria-hidden="true">M</span>
            <span lang="en" dir="ltr">{{ 'app.name' | t }}</span>
          </span>
          <adm-language-toggle />
        </div>
        <div class="stack-tight">
          <h1>{{ 'signin.title' | t }}</h1>
          <p class="page-lead">{{ 'signin.lead' | t }}</p>
        </div>
        @switch (session.state()) {
          @case ('no-account') {
            <p class="notice notice-warning" role="alert">{{ 'signin.noAccount' | t }}</p>
            <button type="button" class="btn btn-primary btn-block" (click)="session.signOut()">
              {{ 'user.signOut' | t }}
            </button>
          }
          @case ('unavailable') {
            <p class="notice notice-error" role="alert">{{ 'signin.unavailable' | t }}</p>
            <button type="button" class="btn btn-primary btn-block" (click)="retry()">
              {{ 'signin.retry' | t }}
            </button>
          }
          @default {
            <button
              type="button"
              class="btn btn-primary btn-block"
              (click)="session.signIn(safeReturnUrl())"
            >
              {{ 'signin.button' | t }}
            </button>
          }
        }
      </div>
    </main>
    <adm-footer />
  `,
})
export class SignIn implements OnInit {
  protected readonly session = inject(Session);
  private readonly router = inject(Router);
  readonly returnUrl = input<string>();

  async ngOnInit(): Promise<void> {
    if ((await this.session.load()) === 'signed-in') {
      await this.router.navigateByUrl(this.safeReturnUrl());
    }
  }

  protected async retry(): Promise<void> {
    if ((await this.session.load(true)) === 'signed-in') {
      await this.router.navigateByUrl(this.safeReturnUrl());
    }
  }

  /** Local paths only (the BFF enforces this too). */
  protected safeReturnUrl(): string {
    const url = this.returnUrl();
    return url && url.startsWith('/') && !url.startsWith('//') && !url.startsWith('/signin')
      ? url
      : '/';
  }
}
