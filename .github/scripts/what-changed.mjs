// Says whether anything but documents changed, for the first job of ci.yml.
//   git diff --name-only --no-renames HEAD^1 HEAD | node .github/scripts/what-changed.mjs
import { existsSync, readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

/** docs/api is code: a test compares it with the running API. A deleted document could be one that a test looks for. */
export function onlyDocuments(files, exists = existsSync) {
  const isDocument = (file) =>
    (/^docs\/(?!api\/)/.test(file) || /^(progress|README|CLAUDE)\.md$/.test(file)) && exists(file);
  return files.length > 0 && files.every(isDocument);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const files = readFileSync(0, 'utf8').split('\n').filter(Boolean);
  console.log(`code=${!onlyDocuments(files)}`);
}
