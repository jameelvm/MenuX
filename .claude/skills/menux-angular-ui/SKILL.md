---
name: menux-angular-ui
description: Use when creating, changing, styling or reviewing Angular code under src/frontend (admin or public app), including screens, forms, API services, routes, translations, Arabic or right-to-left layout, 409 edit conflicts, photo uploads, bundle budget warnings, or check-rtl-css and missing-dictionary-key failures.
---

# MenuX Angular UI

## Overview

Angular 22 workspace with two apps: `admin` (prefix `adm`, in use) and `public` (prefix `pub`, still a placeholder). **Every admin screen works in English and Arabic, shows every state, and lets the API decide authorization.**

**Guest features in `public`:** ADR-05 is accepted (2026-12-22, doc 13 §1j), but build only what an approved week-7 plan covers. `public` is a separate lightweight build: no admin code, admin UI library or unnecessary dependency; data only from published static files, never the API; budget and browser matrix in doc 04 §6.2.1–6.2.2.

## Where things go (`projects/admin/src/app`)

| Folder | Contents |
|---|---|
| `core/` | API services with their types, session, business store, guards, i18n, money, localized text |
| `pages/<feature>/` | Screens, plus pure form logic in `*-form.ts` with its own spec |
| `shared/` | Reusable controls, e.g. `adm-combobox` |
| `shell/` | Top bar, footer, language toggle |
| `public/i18n/{en,ar}.json` | UI texts |

## Component conventions

- Standalone components; don't write `standalone: true`. Use `inject()`, `signal`, `computed`, `input()`, `output()`, `viewChild()`.
- `@if`, `@for (…; track x.id)` and `@switch`, never `*ngIf` or `*ngFor`.
- Template-only members are `protected`; dependencies are `private readonly`.
- Lazy-load feature screens with `loadComponent`. Initial bundle: warning at 500 kB, error at 1 MB. Don't raise the budget to silence it.
- Keep validation and request mapping in pure functions (`validateLocation`, `toCreateRequest`) so they test without a DOM.
- Search inputs use `[value]` + `(input)`. An `ngModel`-bound search field once froze the tab.
- Read `core/` and `shared/` before adding a helper or dependency.

## Calling the API

Put calls in an `@Injectable({ providedIn: 'root' })` service in `core/`, returning promises. Writes return a `SaveResult<T>`, so screens handle outcomes rather than exceptions:

```ts
export type LocationResult = SaveResult<Location>;

async update(id: string, request: UpdateLocationRequest): Promise<LocationResult> {
  try {
    return { kind: 'saved', value: await firstValueFrom(this.http.put<Location>(`${BASE}/${id}`, request)) };
  } catch (error) {
    return toSaveFailure(error); // 400 invalid · 403 forbidden · 404 not-found · 409 conflict · else failed
  }
}
```

- `apiInterceptor` adds `X-Tenant-Id`. Never put the tenant in a URL or body. For `/api/me*` and creating a business, pass `withoutBusiness()` as the request context.
- Angular's XSRF support sends `X-XSRF-TOKEN`. Authentication is the BFF cookie session: no tokens in the browser, ever.
- Use relative URLs (`/api/…`); the dev server proxies them.
- Hiding a button isn't authorization. Show `403` as a clear message.

## Edit conflicts (T9 option A)

Send the loaded `version` (menus: `draftVersion`) with every save that supports it. On `conflict`:

1. Keep the user's unsaved values on screen.
2. Show the `conflict.title` / `conflict.text` notice with `role="alert"`.
3. Offer one button, `conflict.reload`, that loads the latest version.

No automatic merge, silent retry or live updates. Model: `pages/catalog/item-editor.{ts,html}`.

## Languages and right-to-left

- All UI text uses `{{ 'key' | t }}` or `i18n.t(key, params)`. Add each key to **both** dictionaries with the same placeholders.
- Keys built at run time (`'locations.status.' + status`) need a spec listing them, as in `menu-texts.spec.ts`.
- API messages are English only: show them in English, and a translated text in Arabic.
- Use CSS logical properties only: `margin-inline-start`, `inset-inline-end`, `text-align: start`, `inline-size`.
- Wrap user or business text in `<bdi>` or use `dir="auto"`. Keep slugs, time zones and currency codes `dir="ltr"`. Mirror directional icons with `icon-directional`.
- Business content is a map by language tag (`en-US`, `ar-AE`). Use `pickText`, `pickLanguage` and `directionOf`.
- Prices are integer minor units: use `core/money.ts`, never floating-point arithmetic in a template.
- Currency, languages, allergens and dietary codes come from `GET /api/catalog/settings` or the business, never constants.
- New Arabic text is a draft until a native speaker reviews it. Say so in your summary.

## Look and feel

- Reuse the tokens and classes in `projects/admin/src/styles.scss` (`.card`, `.btn`, `.btn-primary`, `.chip`, `.notice`, `.field`, `.empty-state`, `.page-header`). No hard-coded colours; no new UI kit or font service.
- Keep the centred column (`--page-width`, 1240 px). Widen only a genuinely crowded screen, and ask first.
- Every data screen has loading, empty, error-with-retry and ready states. Don't flash the empty state before the first load.
- Accessibility target is WCAG 2.2 AA: labels on inputs, `aria-invalid` + `aria-describedby` on errors, `role="alert"` for errors and `role="status"` for progress, a keyboard alternative for drag-and-drop.
- Confirm destructive actions with an in-page `<dialog>`, never `confirm()` or `alert()`.

```html
@if (error()) {
  <div class="notice notice-error" role="alert">
    <span>{{ 'error.generic' | t }}</span>
    <button type="button" class="btn btn-small" (click)="load()">{{ 'common.retry' | t }}</button>
  </div>
} @else if (loading()) {
  <p class="muted" role="status">{{ 'common.loading' | t }}</p>
} @else if (shown().length === 0) {
  <section class="empty-state"><h2>{{ 'locations.emptyTitle' | t }}</h2></section>
} @else {
  @for (location of shown(); track location.id) { <bdi>{{ location.name }}</bdi> }
}
```

## Before reporting done

From `src/frontend`:

```bash
npm run check:rtl
npx ng build admin
npx ng test admin --watch=false
```

Also build and test `public` if you changed it or shared configuration. Check changed screens in a browser in **both** languages, including an error and an empty state. If you couldn't, say so. Local setup is in `src/frontend/README.md`.

## Common mistakes

| Mistake | Instead |
|---|---|
| `margin-left`, `left:`, `text-align: right` | Logical properties; CI rejects physical ones |
| Key added only to `en.json` | Add to both; a spec compares them |
| Clearing the form on `409` | Keep values, offer reload |
| Inventing an allergen, dietary or location type value | Use API values; keep and show unknown stored values |
| `innerHTML` for menu text | Plain interpolation; rich text isn't allowed |
