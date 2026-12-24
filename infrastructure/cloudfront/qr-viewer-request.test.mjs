// node --test infrastructure/cloudfront/  (local edge-format validation, slice 6e; the AWS deployment is pending AWS)
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

// CloudFront Functions are plain scripts with a global handler, not modules: load the file as CloudFront does.
const source = readFileSync(new URL('./qr-viewer-request.js', import.meta.url), 'utf8');
const handler = new Function(`${source}\nreturn handler;`)();
const run = (uri) => handler({ request: { method: 'GET', uri, querystring: {}, headers: {} } });

const code = 'Ab3_-xYz0123456789AbCd'; // 22 characters
assert.equal(code.length, 22);

test('a well-formed QR address is served the guest app', () => {
  assert.equal(run(`/q/${code}`).uri, '/index.html');
});

test('a shared link is served the guest app, a malformed one answers 404', () => {
  assert.equal(run('/m/palm-court/downtown').uri, '/index.html');
  for (const uri of ['/m', '/m/', '/m/palm-court', '/m/palm-court/', '/m/Palm/x', '/m/a/b/c', '/m/a/b/', '/m/a/../b']) {
    assert.equal(run(uri).statusCode, 404, uri);
  }
});

test('a well-formed QR file passes unchanged', () => {
  assert.equal(run(`/data/qr/${code}.json`).uri, `/data/qr/${code}.json`);
});

test('malformed QR addresses and files answer 404 at the edge', () => {
  const bad = [
    '/q/', '/q', `/q/${code.slice(1)}`, `/q/${code}A`, `/q/${code}/`, `/q/${code.slice(0, 21)}=`, `/q/${code.slice(0, 21)}.`,
    `/q/${code.slice(0, 21)}%`, `/q/../${code}`, `/q/${code}/x`, `/q/${code.slice(0, 21)}é`,
    '/data/qr/', `/data/qr/${code}`, `/data/qr/${code}.JSON`, `/data/qr/${code.slice(1)}.json`, `/data/qr/x/${code}.json`,
  ];
  for (const uri of bad) {
    const response = run(uri);
    assert.equal(response.statusCode, 404, uri);
    assert.equal(response.headers['cache-control'].value, 'public, max-age=300');
  }
});

test('other public paths are left alone', () => {
  for (const uri of ['/', '/index.html', '/data/routes/cafe/downtown.json', '/data/t/x/locations/y/manifest.json', '/qr', '/assets/q/x']) {
    assert.equal(run(uri).uri, uri);
  }
});
