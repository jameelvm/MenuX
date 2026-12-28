# MenuX frontend

Angular 22 workspace with two applications:

- `admin`: the business admin app (P2, approved 2026-12-06: static Angular app rendered in the browser,
  runtime `en`/`ar` UI dictionaries, right-to-left from day one).
- `public`: the guest menu app (ADR-05 accepted 2026-12-22: static app, separate build, no admin code).

## Running the admin app locally

The admin app talks to the API through the BFF cookie session, so the browser must see one site. The
dev server runs on **https://localhost:4200** and forwards `/api`, `/bff`, `/signin-oidc` and
`/signout-callback-oidc` to the API on `https://localhost:54053` (`projects/admin/proxy.conf.json`).
It also forwards `/s3` to LocalStack (`http://localhost:4566`): in Development the API returns presigned
upload URLs and image URLs under `/s3` (`Media:UploadBaseUrl`, `Media:PublicBaseUrl`), so photo uploads
are same-origin and need no bucket CORS locally.

1. Start the local services (`docker compose up -d` in the repository root) and the API
   (`dotnet run --project src/backend/src/Host.Api`).
2. Start the admin dev server and open https://localhost:4200:
   - **Trusted certificate (recommended):** trust the ASP.NET development certificate once
     (`dotnet dev-certs https --trust`, current user only; undo with `dotnet dev-certs https --clean`),
     export it with `npm run cert:export` (writes `.cert/localhost.pem` and the unencrypted
     `.cert/localhost.key`; the folder is git-ignored), then `npm run start:trusted`.
   - **Without it:** `npm start` uses a self-signed certificate that the browser warns about.
3. Sign in with a synthetic test user from `infrastructure/local/keycloak/menux-realm.json`.
4. For item photos, also run the worker (`dotnet run --project src/backend/src/Host.Worker`): it turns
   uploads into WebP renditions; without it a photo stays "Preparing the photo…".

The Keycloak realm allows `https://localhost:4200/signin-oidc` since week 4. Keycloak imports the realm
only when it doesn't exist yet: after pulling this change, recreate the container once
(`docker compose up -d --force-recreate keycloak`; local test data in Keycloak is reset).

## Running the guest app locally

The menu editor's Design tab shows the guest app in a frame. That is a build of its own: `npm run start:trusted` makes it
first (`npm run build:preview`, into `dist/preview`); run it again after changing the guest app or a design.

`npm run start:guest` serves it on **http://localhost:4300**, the address in the local QR codes. It reads only the
published files: `/data` is forwarded to the public bucket in LocalStack (`projects/public/proxy.conf.json`). The API
isn't needed to read a menu. Open a QR code's address from the admin app's QR screen, or
http://localhost:4300/m/demo-palm-court/riverside for the sample restaurant below.

`npm run check:guest` (also in CI) refuses admin code, other packages and API addresses in this app.

## Sample restaurant and local data

With the local services, the API and the worker running:

```bash
node infrastructure/local/demo-data/seed.mjs
```

It creates "Palm Court Kitchen (demo)" through the normal API: 60 invented items in 8 sections, English and
Arabic, with drawn placeholder photos, a published menu and a QR code. Sign in as `owner.a@example.test` to see
it. It is safe to repeat: it adds what is missing and never overwrites or deletes anything. The Arabic texts are drafts.

Local menus, photos and published files survive a Docker restart: DynamoDB Local writes to a volume, and
LocalStack's S3 files are copied to a volume every 3 seconds and put back at start (`infrastructure/local/localstack`;
latest versions only, a change in the last seconds before a crash can be lost). Queues are not kept: **restart the
worker after restarting LocalStack**, because it creates them when it starts. `docker compose down -v` deletes all
local data, including PostgreSQL.

## Interface languages and right-to-left

- UI texts live in `projects/admin/public/i18n/en.json` and `ar.json` and are loaded at run time
  (no per-locale builds). Every key must exist in both files with the same placeholders (unit test).
- Switching to Arabic sets `<html lang="ar" dir="rtl">`; styles use only CSS logical properties.
  `npm run check:rtl` (also in CI) rejects physical `left`/`right` CSS.
- The Arabic texts are a first draft and need review by a native speaker before real tenants (L4).

## Look and feel

- The admin app follows the Menu Studio design (artifact "Menu Item Editor", 2026-11-21): warm off-white
  background, white 12 px cards, green accent `#1F6F5C`, 44 px controls, pill navigation and chips. Design
  tokens are CSS custom properties at the top of `projects/admin/src/styles.scss`.
- Fonts: Inter and Noto Sans Arabic, self-hosted from npm (`@fontsource-variable/inter`,
  `@fontsource/noto-sans-arabic` 400/600, OFL-1.1) and listed in the admin `styles` in `angular.json`. No
  font service is called. One stack serves both languages; `unicode-range` loads only the files a page needs.

## Checks

```bash
npm ci
npm run check:rtl
npm run check:guest
npx ng build admin && npx ng build public
npx ng test admin --watch=false && npx ng test public --watch=false
npm run check:browsers   # guest app in real browsers; build public first
npm run check:speed      # Lighthouse, about a minute
```

The browser check uses the installed Chrome and Edge, plus Safari's engine and Firefox, which are downloaded once
with `npx playwright install webkit firefox`. Without them: `npm run check:browsers -- --project=chrome-phone`.
