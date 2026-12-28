// Serves the production build of the guest app like the public host will: compressed, with the strict
// Content-Security-Policy, and only for the two guest addresses. Local use only.
// The admin app's preview build is at /preview/, as on the admin host: the same policy, but its own host may frame it.
//   node e2e/server.mjs    (after `npx ng build public` and `npm run build:preview`)
import { createHash } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import http from 'node:http';
import { extname } from 'node:path';
import { pathToFileURL } from 'node:url';
import { gzipSync } from 'node:zlib';
import { drawPhoto } from '../../../infrastructure/local/demo-data/photo.mjs';
import { files } from './site.mjs';

export const PORT = 4311;
const ROOT = new URL('../dist/public/browser/', import.meta.url);
const PREVIEW = new URL('../dist/preview/browser/', import.meta.url);
const TYPES = {
  '.css': 'text/css',
  '.html': 'text/html; charset=utf-8',
  '.ico': 'image/x-icon',
  '.js': 'text/javascript',
  '.json': 'application/json',
  '.png': 'image/png',
  '.svg': 'image/svg+xml',
  '.woff2': 'font/woff2',
};

export function start() {
  const index = readFileSync(new URL('index.html', ROOT), 'utf8');
  const style = createHash('sha256')
    .update(/<style>([\s\S]*?)<\/style>/.exec(index)[1].replaceAll('\r\n', '\n')) // as browsers read it
    .digest('base64');
  const policy =
    `default-src 'none'; script-src 'self'; style-src 'self' 'sha256-${style}'; img-src 'self'; font-src 'self'; ` +
    `connect-src 'self'; base-uri 'self'; form-action 'none'; frame-ancestors 'none'`;
  const photos = Array.from({ length: 8 }, (_, i) => drawPhoto(i + 1));
  const built = new Map(); // compressed once, so the server's own speed doesn't change the measurements

  function answer(path) {
    if (path.includes('/photos/')) {
      return {
        type: '.png',
        body: photos[createHash('sha256').update(path).digest()[0] % photos.length],
      };
    }
    if (files.has(path)) {
      const content = files.get(path);
      return typeof content === 'number'
        ? { status: content }
        : { type: '.json', body: gzipSync(JSON.stringify(content)), gzip: true };
    }
    const file = /^\/(q\/[\w-]{22}|m\/[a-z0-9-]+\/[a-z0-9-]+)\/?$/.test(path)
      ? 'index.html'
      : path.slice(1);
    const preview = file.startsWith('preview/');
    const root = preview ? PREVIEW : ROOT;
    const url = new URL(preview ? file.slice('preview/'.length) : file, root);
    if (!file || !url.href.startsWith(root.href) || !existsSync(url) || !TYPES[extname(file)]) {
      return { status: 404 };
    }
    const body = readFileSync(url);
    const gzip = !['.woff2', '.ico'].includes(extname(file)); // fonts are compressed already
    return { type: extname(file), body: gzip ? gzipSync(body) : body, gzip };
  }

  const server = http.createServer((request, response) => {
    const { pathname } = new URL(request.url, 'http://localhost');
    if (!built.has(pathname)) {
      built.set(pathname, answer(pathname));
    }
    const { status = 200, type, body = '', gzip } = built.get(pathname);
    response.writeHead(status, {
      ...(type && { 'content-type': TYPES[type] }),
      ...(gzip && { 'content-encoding': 'gzip' }),
      'content-length': Buffer.byteLength(body),
      'content-security-policy': pathname.startsWith('/preview/')
        ? policy.replace("frame-ancestors 'none'", "frame-ancestors 'self'")
        : policy,
      'x-content-type-options': 'nosniff',
      'referrer-policy': 'no-referrer',
      'cache-control': type === '.png' || type === '.woff2' ? 'max-age=3600' : 'no-cache',
    });
    response.end(body);
  });
  return new Promise((resolve) => server.listen(PORT, '127.0.0.1', () => resolve(server)));
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) {
  await start();
  console.log(`Guest app: http://127.0.0.1:${PORT}`);
}
