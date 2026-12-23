// Creates the sample restaurant (menu.mjs) through the normal local API: same rules as the admin app.
//   node infrastructure/local/demo-data/seed.mjs
// Needs the local services, the API and the worker. Safe to repeat: it adds only what is missing and never
// overwrites or deletes anything. Local addresses only.
import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import http from 'node:http';
import https from 'node:https';
import { business, extras, location, menu, qrName, sections, soldOut } from './menu.mjs';
import { drawPhoto } from './photo.mjs';

const USER = 'owner.a@example.test';
const API = localUrl(process.env.MENUX_API ?? 'https://localhost:54053');
const S3 = localUrl(process.env.MENUX_S3 ?? 'http://localhost:4566');

function localUrl(value) {
  const url = new URL(value);
  if (!['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)) {
    throw new Error(`Only a local address is allowed, not ${url.hostname}.`);
  }
  return url;
}

const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const jars = new Map(); // host:port -> cookies

/** One request, no redirects followed. The development certificate isn't checked: every address is local. */
function send(method, address, { headers = {}, body } = {}) {
  const url = localUrl(address);
  const jar = jars.get(url.host) ?? new Map();
  jars.set(url.host, jar);
  const all = { ...headers };
  if (jar.size) all.Cookie = [...jar].map(([k, v]) => `${k}=${v}`).join('; ');
  if (body !== undefined) all['Content-Length'] = Buffer.byteLength(body);
  return new Promise((resolve, reject) => {
    const client = url.protocol === 'https:' ? https : http;
    const request = client.request(url, { method, headers: all, rejectUnauthorized: false }, (response) => {
      const parts = [];
      response.on('data', (d) => parts.push(d));
      response.on('error', reject);
      response.on('end', () => {
        for (const cookie of response.headers['set-cookie'] ?? []) {
          const [pair] = cookie.split(';');
          jar.set(pair.slice(0, pair.indexOf('=')), pair.slice(pair.indexOf('=') + 1));
        }
        resolve({ status: response.statusCode, headers: response.headers, text: Buffer.concat(parts).toString('utf8') });
      });
    });
    request.on('error', (e) => reject(new Error(`${url.origin} doesn't answer (${e.code ?? e.message}). Is it running?`)));
    request.end(body);
  });
}

const decode = (s) => s.replaceAll('&#x3a;', ':').replaceAll('&#x2f;', '/').replaceAll('&quot;', '"').replaceAll('&#39;', "'").replaceAll('&amp;', '&');
const formAction = (html) => decode(/<form[^>]*action="([^"]+)"/i.exec(html)?.[1] ?? '');
const FORM = { 'Content-Type': 'application/x-www-form-urlencoded' };

/** The browser's sign-in, with the synthetic test user from the local Keycloak realm file. */
async function signIn() {
  const realm = JSON.parse(readFileSync(new URL('../keycloak/menux-realm.json', import.meta.url), 'utf8'));
  const password = realm.users.find((u) => u.username === USER).credentials[0].value;
  let page = await send('GET', new URL('/bff/login?returnUrl=%2F', API));
  let at = API;
  while (page.status >= 300 && page.status < 400) {
    at = new URL(page.headers.location, at);
    page = await send('GET', at);
  }
  const credentials = new URLSearchParams({ username: USER, password, credentialId: '' }).toString();
  const answer = await send('POST', new URL(formAction(page.text), at), { headers: FORM, body: credentials });
  const callback = formAction(answer.text);
  if (!callback.endsWith('/signin-oidc')) throw new Error(`Sign-in as ${USER} failed.`);
  const fields = [...answer.text.matchAll(/<input[^>]*name="([^"]+)"[^>]*value="([^"]*)"/gi)].map((m) => [m[1], decode(m[2])]);
  await send('POST', new URL(new URL(callback).pathname, API), { headers: FORM, body: new URLSearchParams(fields).toString() });
  if ((await send('GET', new URL('/bff/session', API))).status !== 200) throw new Error('No session after the sign-in.');
}

let tenantId;
async function api(method, path, body, headers = {}) {
  for (;;) {
    const all = { ...headers, 'X-XSRF-TOKEN': decodeURIComponent(jars.get(API.host).get('__Host-XSRF-TOKEN') ?? '') };
    if (tenantId) all['X-Tenant-Id'] = tenantId;
    if (body !== undefined) all['Content-Type'] = 'application/json';
    const r = await send(method, new URL(path, API), { headers: all, body: body === undefined ? undefined : JSON.stringify(body) });
    if (r.status === 429) {
      const seconds = Number(r.headers['retry-after'] ?? 5);
      console.log(`  Request limit reached, waiting ${seconds} s …`);
      await wait(seconds * 1000);
      continue;
    }
    if (r.status >= 400) throw new Error(`${method} ${path} → ${r.status} ${r.text.slice(0, 600)}`);
    return r.text ? JSON.parse(r.text) : null;
  }
}

const text = ([en, ar]) => ({ 'en-US': en, ar });
const usd = (amount) => ({ amount, currency: 'USD' });
const english = (thing) => thing.name['en-US'];

/** Polls until `done` returns something; background work (photos, publishing) needs the worker. */
async function until(what, read, done) {
  for (const end = Date.now() + 120_000; Date.now() < end; ) {
    await wait(1500); // waiting first keeps the polling well under the request limit
    const result = done(await read());
    if (result) return result;
  }
  throw new Error(`${what} didn't finish in two minutes. Is the worker running?`);
}

async function uploadPhoto(index) {
  const png = drawPhoto(index);
  const { asset, uploadUrl, method, headers } = await api('POST', '/api/media/uploads', { contentType: 'image/png', bytes: png.length });
  const put = await send(method, new URL(uploadUrl.replace(/^\/s3/, ''), S3), { headers, body: png });
  if (put.status !== 200) throw new Error(`Photo upload → ${put.status} ${put.text.slice(0, 300)}`);
  await api('POST', `/api/media/${asset.id}/complete`);
  return until('A photo', () => api('GET', `/api/media/${asset.id}`), (a) => {
    if (a.status === 'rejected') throw new Error(`Photo rejected: ${a.rejectReason}`);
    return a.status === 'ready' && a.id;
  });
}

async function allItems() {
  const items = [];
  let cursor;
  do {
    const page = await api('GET', `/api/catalog/items?limit=100${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ''}`);
    items.push(...page.items);
    cursor = page.nextCursor;
  } while (cursor);
  return new Map(items.map((i) => [english(i), i]));
}

console.log(`Signing in as ${USER} …`);
await signIn();

const { tenants } = await api('GET', '/api/me/tenants').then((r) => (Array.isArray(r) ? { tenants: r } : r));
const tenant = tenants.find((t) => (t.slug ?? t.tenantSlug) === business.slug) ?? (await api('POST', '/api/tenants', business));
tenantId = tenant.id ?? tenant.tenantId;
const settings = await api('GET', '/api/catalog/settings');
if (!settings.supportedLanguages.includes('ar')) throw new Error('The sample business does not offer Arabic.');
const places = await api('GET', '/api/locations').then((r) => (Array.isArray(r) ? r : r.locations));
const place = places.find((l) => l.slug === location.slug) ?? (await api('POST', '/api/locations', location));
console.log(`Business: ${business.displayName}, location: ${location.name}`);

const groups = await api('GET', '/api/catalog/modifier-groups').then((r) => (Array.isArray(r) ? r : (r.groups ?? r.items ?? r.modifierGroups)));
const groupIds = {};
for (const [key, g] of Object.entries(extras)) {
  const found = groups.find((x) => english(x) === g.name[0]) ?? (await api('POST', '/api/catalog/modifier-groups', {
    name: text(g.name), minSelections: g.min, maxSelections: g.max,
    options: g.options.map(([en, ar, cents]) => ({ name: text([en, ar]), priceDelta: usd(cents) })),
  }));
  groupIds[key] = found.id;
}

const items = await allItems();
const wanted = sections.flatMap((s) => s.items);
const missing = wanted.map((item, i) => [i + 1, item]).filter(([, [en]]) => !items.has(en));
let added = 0;
async function addItems() {
  for (let next = missing.shift(); next; next = missing.shift()) {
    const [index, [en, ar, enText, arText, price, allergens, dietary, extraKeys = []]] = next;
    const sizes = Array.isArray(price);
    items.set(en, await api('POST', '/api/catalog/items', {
      name: text([en, ar]), description: text([enText, arText]),
      price: sizes ? null : usd(price),
      variants: sizes ? price.map(([e, a, cents]) => ({ name: text([e, a]), price: usd(cents) })) : [],
      modifierGroupIds: extraKeys.map((k) => groupIds[k]), allergens, dietary, imageAssetId: await uploadPhoto(index),
    }));
    if (++added % 10 === 0) console.log(`  ${added} items added …`);
  }
}
await Promise.all([addItems(), addItems(), addItems(), addItems()]); // four photos at a time
console.log(`Items: ${added} added, ${wanted.length - added} already there`);

const menus = await api('GET', '/api/menus').then((r) => r.menus);
const existing = menus.find((m) => english(m) === menu.name[0]);
let draft = existing ? await api('GET', `/api/menus/${existing.id}`) : await api('POST', '/api/menus', { name: text(menu.name), description: text(menu.description) });
const change = async (method, path, body) => {
  draft = await api(method, `/api/menus/${draft.id}${path}`, { ...body, draftVersion: draft.draftVersion });
};
if (!existing) await change('PUT', '/locations', { locationIds: [place.id] });
for (const s of sections) {
  const find = () => draft.sections.find((x) => english(x) === s.name[0]);
  if (!find()) await change('POST', '/sections', { name: text(s.name) });
  for (const [en] of s.items) {
    const itemId = items.get(en).id;
    if (find().items.some((p) => p.itemId === itemId)) continue;
    await change('POST', `/sections/${find().id}/items`, { itemId });
    if (en === soldOut) await change('PUT', `/sections/${find().id}/items/${itemId}/sold-out`, { soldOut: true });
  }
}

const live = await api('GET', `/api/menus/${draft.id}/publication`);
if (live.status === 'LIVE' && !draft.hasUnpublishedChanges) {
  console.log('Menu: already live');
} else {
  const job = await api('POST', `/api/menus/${draft.id}/publish`, { expectedDraftVersion: draft.draftVersion }, { 'Idempotency-Key': randomUUID() });
  const end = await until('Publishing', () => api('GET', `/api/menus/${draft.id}/publish-jobs/${job.jobId}`), (j) =>
    ['LIVE', 'UNCHANGED', 'FAILED', 'SUPERSEDED'].includes(j.status) && j);
  if (['FAILED', 'SUPERSEDED'].includes(end.status)) throw new Error(`Publishing ended ${end.status}: ${JSON.stringify(end.errors)}`);
  console.log(`Menu: published (${end.status})`);
}

const { codes } = await api('GET', `/api/locations/${place.id}/qr-codes`);
const code = codes.find((c) => c.status === 'ACTIVE') ??
  (await api('POST', `/api/locations/${place.id}/qr-codes`, { name: qrName }, { 'Idempotency-Key': randomUUID() }));
console.log(`QR address: ${code.url}\nDone. In the admin app, sign in as ${USER} and choose "${business.displayName}".`);
