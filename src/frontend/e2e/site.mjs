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
/** 22 characters, as in a real QR address. */
const code = (name) =>
  name.length > 22
    ? createHash('sha256').update(name).digest('hex').slice(0, 22)
    : name.padEnd(22, '0');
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
const keyOf = (content) =>
  `data/t/${TENANT}/snapshots/${createHash('sha256').update(JSON.stringify(content)).digest('hex')}.json`;
const snapshotKey = keyOf(snapshot);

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
/** The same menu in an approved design (doc 13 §1l); names and colours are the backend's own. */
const heritage = example('snapshot-design.json').design;
const designed = (design, menu = snapshot) => {
  const content = { ...menu, design };
  const key = keyOf(content);
  return { content, key, menus: [{ ...reference.menus[0], snapshotKey: key }] };
};
const classic = designed(heritage);
const dotted = designed({
  ...heritage,
  options: { ...heritage.options, ornament: 'none', price: 'dotted' },
});
const unknown = designed({ ...heritage, version: 99 });
const garden = example('snapshot-design-garden-fresh.json').design;
/** The reference menu where only the dishes that `keep` names still have their photo. */
const withPhotos = (keep) => ({
  ...snapshot,
  sections: snapshot.sections.map((s, section) => ({
    ...s,
    items: s.items.map((i, index) => (keep(section, index) ? i : { ...i, image: null })),
  })),
});
const fresh = designed(garden);
const freshDishes = designed({
  ...garden,
  options: { ...garden.options, ornament: 'none', photos: 'dishes' },
});
// The first section's photo comes from its third dish; the second section has none.
const freshSome = designed(
  garden,
  withPhotos((section, index) => section !== 1 && index % 3 === 2),
);
const freshNone = designed(
  garden,
  withPhotos(() => false),
);
const minimal = designed(example('snapshot-design-modern-minimal.json').design);
const rustic = designed(example('snapshot-design-rustic-vintage.json').design);
const arabesque = designed(example('snapshot-design-contemporary-arabic.json').design);
const dark = designed(example('snapshot-design-dark-elegance.json').design);
const bistro = example('snapshot-design-modern-bistro.json').design;
const cards = designed(bistro);
const cardsSmall = designed({
  ...bistro,
  options: { ...bistro.options, ornament: 'none', photos: 'small' },
});
// Dishes with and without a photo side by side; the second section has none.
const cardsSome = designed(
  bistro,
  withPhotos((section, index) => section !== 1 && index % 3 !== 1),
);
const cardsNone = designed(
  bistro,
  withPhotos(() => false),
);
const trattoria = example('snapshot-design-rustic-bistro.json').design;
const turns = designed(trattoria);
const turnsBeside = designed({
  ...trattoria,
  options: { ...trattoria.options, ornament: 'none', photos: 'beside' },
});
// The first section's large photo comes from its third dish; the second section has none.
const turnsSome = designed(
  trattoria,
  withPhotos((section, index) => section !== 1 && index % 3 === 2),
);
const turnsNone = designed(
  trattoria,
  withPhotos(() => false),
);
/** The new font combinations (doc 13 §1l), each on its design: at `{name}` and `{name}-ar`. */
export const combinations = Object.entries({
  'cafe-sign': bistro,
  'fresh-market': garden,
  trattoria,
  'elegant-heritage': heritage,
  gallery: example('snapshot-design-modern-minimal.json').design,
  'printing-press': example('snapshot-design-rustic-vintage.json').design,
  calligrapher: example('snapshot-design-contemporary-arabic.json').design,
  'luxury-editorial': example('snapshot-design-dark-elegance.json').design,
}).map(([name, design]) => ({
  name,
  template: design.template,
  ...designed({ ...design, typography: { key: name, own: false, version: 1 } }),
}));
const ownFonts = designed({
  ...bistro,
  typography: { key: 'soft-bistro', own: true, version: 1 },
});
const unknownFonts = designed({
  ...bistro,
  typography: { key: 'cafe-sign', own: false, version: 99 },
});
/** Menus that are hard to lay out, in the standard look and in every design: at `{menu}-{template}` and `…-ar`. */
const longDish = (index) => ({
  name: text([
    [
      'Slow-roasted shoulder of lamb with caramelised onions, toasted almonds, saffron rice and pomegranate molasses',
      'Donaudampfschifffahrtsgesellschaftskapitänsschnitzel',
      'Chef’s tasting plate for the whole table',
    ][index % 3],
    [
      'كتف خروف مطهو ببطء مع البصل المكرمل واللوز المحمص وأرز الزعفران ودبس الرمان',
      'والمستشفياتوالمطاعموالمقاهيوالاستراحات',
      'طبق الشيف للمائدة كلها',
    ][index % 3],
  ]),
  description: text([
    'Marinated overnight, roasted for eight hours and finished over charcoal. '.repeat(4).trim(),
    'متبل طوال الليل ومشوي لمدة ثماني ساعات ثم يُنهى على الفحم. '.repeat(4).trim(),
  ]),
});
const LABELS = {
  allergens: [...new Set(snapshot.sections.flatMap((s) => s.items.flatMap((i) => i.allergens)))],
  dietary: [...new Set(snapshot.sections.flatMap((s) => s.items.flatMap((i) => i.dietary)))],
};
const hard = {
  ...snapshot,
  name: text([
    'Weekend Brunch, Lunch and Early Dinner Menu for Families and Friends',
    'قائمة الفطور المتأخر والغداء والعشاء المبكر للعائلات والأصدقاء',
  ]),
  description: longDish(0).description,
  sections: snapshot.sections.slice(0, 4).map((s, section) => ({
    ...s,
    name:
      section % 2
        ? text([
            'From the charcoal grill, served with bread and pickles',
            'من مشاوي الفحم، تُقدم مع الخبز والمخللات',
          ])
        : s.name,
    description: longDish(0).description,
    items: s.items.slice(0, 5).map((i, index) => ({
      ...i,
      ...(index === 3 ? {} : longDish(index)),
      ...LABELS,
      calories: 1250,
      soldOut: index === 1,
      price: index % 2 ? usd(1_234_567) : null,
      variants:
        index % 2
          ? []
          : Array.from({ length: 6 }, (_, v) => ({
              calories: 2100,
              id: id(`size ${section} ${index} ${v}`),
              name: text(['Sharing platter for four to six people', 'طبق للمشاركة لأربعة إلى ستة']),
              price: usd(12_500 + v * 111_111),
            })),
    })),
  })),
};
const tiny = {
  ...snapshot,
  description: {},
  sections: [
    {
      ...snapshot.sections[0],
      items: snapshot.sections[0].items.slice(0, 2).map((i) => ({
        ...i,
        allergens: [],
        description: {},
        dietary: [],
        image: null,
        modifierGroups: [],
      })),
    },
  ],
};
const large = {
  ...snapshot,
  sections: [1, 2, 3].flatMap((round) =>
    snapshot.sections.map((s) => ({
      ...s,
      id: id(`${s.id} ${round}`),
      items: s.items.map((i) => ({ ...i, id: id(`${i.id} ${round}`) })),
    })),
  ),
};
export const DESIGNS = {
  standard: undefined,
  'classic-heritage': heritage,
  'garden-fresh': garden,
  'modern-minimal': example('snapshot-design-modern-minimal.json').design,
  'rustic-vintage': example('snapshot-design-rustic-vintage.json').design,
  'contemporary-arabic': example('snapshot-design-contemporary-arabic.json').design,
  'dark-elegance': example('snapshot-design-dark-elegance.json').design,
  'modern-bistro': bistro,
  'rustic-bistro': trattoria,
};
const difficult = Object.entries({ hard, tiny, large }).flatMap(([menu, content]) =>
  Object.entries(DESIGNS).map(([template, design]) => ({
    name: `${menu}-${template}`,
    ...(menu === 'hard' && {
      businessName: 'The Old Harbour Seafood, Grill and Garden Restaurant',
      locationName: 'Riverside Promenade, next to the Museum of Modern Art',
    }),
    ...designed(design, content),
  })),
);
const lunch = example('manifest.json'); // Mondays 11:00 to 15:00, New York

const manifests = {
  menu: reference,
  arabic: { ...reference, defaultLanguage: 'ar' },
  heritage: { ...reference, menus: classic.menus },
  heritageArabic: { ...reference, defaultLanguage: 'ar', menus: classic.menus },
  heritageDotted: { ...reference, menus: dotted.menus },
  heritageUnknown: { ...reference, menus: unknown.menus },
  garden: { ...reference, menus: fresh.menus },
  gardenArabic: { ...reference, defaultLanguage: 'ar', menus: fresh.menus },
  gardenDishes: { ...reference, menus: freshDishes.menus },
  gardenSome: { ...reference, menus: freshSome.menus },
  gardenNone: { ...reference, menus: freshNone.menus },
  minimal: { ...reference, menus: minimal.menus },
  minimalArabic: { ...reference, defaultLanguage: 'ar', menus: minimal.menus },
  rustic: { ...reference, menus: rustic.menus },
  rusticArabic: { ...reference, defaultLanguage: 'ar', menus: rustic.menus },
  arch: { ...reference, menus: arabesque.menus },
  archArabic: { ...reference, defaultLanguage: 'ar', menus: arabesque.menus },
  dark: { ...reference, menus: dark.menus },
  darkArabic: { ...reference, defaultLanguage: 'ar', menus: dark.menus },
  bistro: { ...reference, menus: cards.menus },
  bistroArabic: { ...reference, defaultLanguage: 'ar', menus: cards.menus },
  bistroSmall: { ...reference, menus: cardsSmall.menus },
  bistroSome: { ...reference, menus: cardsSome.menus },
  bistroNone: { ...reference, menus: cardsNone.menus },
  turns: { ...reference, menus: turns.menus },
  turnsArabic: { ...reference, defaultLanguage: 'ar', menus: turns.menus },
  turnsBeside: { ...reference, menus: turnsBeside.menus },
  turnsSome: { ...reference, menus: turnsSome.menus },
  turnsNone: { ...reference, menus: turnsNone.menus },
  ownFonts: { ...reference, menus: ownFonts.menus },
  unknownFonts: { ...reference, menus: unknownFonts.menus },
  ...Object.fromEntries(
    combinations.flatMap(({ name, menus }) => [
      [name, { ...reference, menus }],
      [`${name}-ar`, { ...reference, defaultLanguage: 'ar', menus }],
    ]),
  ),
  ...Object.fromEntries(
    difficult.flatMap(({ name, menus, businessName, locationName }) => {
      const names = businessName ? { businessName, locationName } : {};
      return [
        [name, { ...reference, ...names, menus }],
        [`${name}-ar`, { ...reference, ...names, defaultLanguage: 'ar', menus }],
      ];
    }),
  ),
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
  ...[
    classic,
    dotted,
    unknown,
    fresh,
    freshDishes,
    freshSome,
    freshNone,
    minimal,
    rustic,
    arabesque,
    dark,
    cards,
    cardsSmall,
    cardsSome,
    cardsNone,
    turns,
    turnsBeside,
    turnsSome,
    turnsNone,
    ownFonts,
    unknownFonts,
    ...combinations,
    ...difficult,
  ].map((d) => [`/${d.key}`, d.content]),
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

/** The same menus as the admin app sends them into its preview frame (`PreviewContent`). */
export const previews = Object.fromEntries(
  [
    'menu',
    'arabic',
    'heritage',
    'heritageArabic',
    'heritageDotted',
    'garden',
    'gardenArabic',
    'gardenDishes',
    'gardenSome',
    'minimal',
    'minimalArabic',
    'rustic',
    'rusticArabic',
    'arch',
    'archArabic',
    'dark',
    'darkArabic',
    'bistro',
    'bistroArabic',
    'bistroSmall',
    'bistroSome',
    'bistroNone',
    'turns',
    'turnsArabic',
    'turnsBeside',
    'turnsSome',
    'turnsNone',
    'cafe-sign',
    'cafe-sign-ar',
  ].map((name) => {
    const manifest = manifests[name];
    const { snapshotKey } = manifest.menus[0];
    const content = files.get(`/${snapshotKey}`);
    const photos = content.sections.flatMap((s) =>
      s.items.flatMap(({ image }) =>
        (image?.renditions ?? []).map(({ width }) => [
          `${image.assetId}/${width}`,
          `/data/t/${TENANT}/photos/${image.assetId}/${width}.webp`,
        ]),
      ),
    );
    return [
      name,
      {
        tenantId: TENANT,
        snapshotKey,
        manifest,
        snapshot: content,
        photos: Object.fromEntries(photos),
      },
    ];
  }),
);
