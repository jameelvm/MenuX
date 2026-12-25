// The published files of a few example locations, for the browser, size and speed checks: no backend needed.
// The small examples are the backend's own (`tests/guest-files`); the reference menu (D7-13) is the 60-item sample
// menu, written in the same format.
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import {
  business,
  extras,
  location,
  menu,
  sections,
  soldOut,
} from '../../../infrastructure/local/demo-data/menu.mjs';

const example = (name) =>
  JSON.parse(readFileSync(new URL(`../../../tests/guest-files/${name}`, import.meta.url), 'utf8'));
const code = (name) => name.padEnd(22, '0');
const text = ([en, ar]) => ({ ar, 'en-US': en });
const usd = (amount) => ({ amount, currency: 'USD' });

/** The same id every time, as varied as a real one, so the file compresses like a real one. */
function id(name) {
  const hex = createHash('sha256').update(name).digest('hex');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-7${hex.slice(13, 16)}-8${hex.slice(17, 20)}-${hex.slice(20, 32)}`;
}

const TENANT = id('tenant');

function group(key) {
  const g = extras[key];
  return {
    id: id(`group ${key}`),
    maxSelections: g.max,
    minSelections: g.min,
    name: text(g.name),
    options: g.options.map(([en, ar, cents]) => ({
      id: id(`option ${key} ${en}`),
      name: text([en, ar]),
      priceDelta: usd(cents),
    })),
  };
}

function item([en, ar, enText, arText, price, allergens, dietary, groups = []]) {
  const assetId = id(`photo ${en}`);
  const file = (width, height) => ({
    height,
    key: `t/${TENANT}/processed/${assetId}/${width}.webp`,
    width,
  });
  return {
    allergens,
    calories: null,
    containsAlcohol: null,
    containsPork: null,
    description: text([enText, arText]),
    dietary,
    halalStatus: null,
    id: id(`item ${en}`),
    image: { assetId, renditions: [file(400, 300), file(1200, 900)] },
    modifierGroups: groups.map(group),
    name: text([en, ar]),
    price: Array.isArray(price) ? null : usd(price),
    priceOverridden: false,
    soldOut: en === soldOut,
    variants: Array.isArray(price)
      ? price.map(([e, a, cents]) => ({
          calories: null,
          id: id(`size ${en} ${e}`),
          name: text([e, a]),
          price: usd(cents),
        }))
      : [],
  };
}

const snapshot = {
  description: text(menu.description),
  menuId: id('menu'),
  name: text(menu.name),
  schemaVersion: 1,
  sections: sections.map((s) => ({
    description: {},
    id: id(`section ${s.name[0]}`),
    items: s.items.map(item),
    name: text(s.name),
  })),
};
const snapshotKey = `data/t/${TENANT}/snapshots/${createHash('sha256').update(JSON.stringify(snapshot)).digest('hex')}.json`;

const reference = {
  businessName: business.displayName,
  defaultLanguage: 'en-US',
  generation: 1,
  languages: business.supportedLanguages,
  locationName: location.name,
  marketPack: 'us-pilot',
  menus: [
    { menuId: snapshot.menuId, name: snapshot.name, publishNumber: 1, schedule: null, snapshotKey },
  ],
  priceNote: text(['Prices are in US dollars.', 'الأسعار بالدولار الأمريكي.']),
  schemaVersion: 1,
  status: 'available',
  taxInclusive: false,
  timeZone: location.timezone,
};
const lunch = example('manifest.json'); // Mondays 11:00 to 15:00, New York

const manifests = {
  menu: reference,
  arabic: { ...reference, defaultLanguage: 'ar' },
  lunch,
  several: {
    ...lunch,
    menus: [
      {
        ...lunch.menus[0],
        menuId: 'drinks',
        name: { 'ar-AE': 'مشروبات', 'en-US': 'Drinks' },
        schedule: null,
      },
      lunch.menus[0],
    ],
  },
  unavailable: example('manifest-unavailable.json'),
};

/** Address path → what a guest finds there. An address that isn't listed is unknown. */
export const addresses = Object.fromEntries(
  [...Object.keys(manifests), 'revoked', 'broken'].map((name) => [name, `/q/${code(name)}`]),
);

/** Path → JSON content, or a status for a failing answer. */
export const files = new Map([
  [`/${snapshotKey}`, snapshot],
  [`/${lunch.menus[0].snapshotKey}`, example('snapshot.json')],
  [`/data/qr/${code('revoked')}.json`, { status: 'revoked' }],
  [`/data/qr/${code('broken')}.json`, 503],
]);
for (const [name, manifest] of Object.entries(manifests)) {
  const key = `data/t/${TENANT}/locations/${id(name)}/manifest.json`;
  files.set(`/${key}`, manifest);
  files.set(`/data/qr/${code(name)}.json`, {
    status: 'active',
    tenantId: TENANT,
    locationId: id(name),
    tenantSlug: business.slug,
    locationSlug: location.slug,
    manifest: key,
  });
}
