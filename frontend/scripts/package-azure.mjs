import assert from 'node:assert/strict';
import { readFile, readdir, writeFile } from 'node:fs/promises';
import { relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'vite';

const args = process.argv.slice(2);
assert.ok(
  args.length === 0 || (args.length === 1 && args[0] === '--test-output'),
);
const output = args.length ? 'test-results/azure-site' : 'dist';
const dist = new URL(`../${output}/`, import.meta.url);
const outDir = fileURLToPath(dist);
await build({ mode: 'azure-hosted', build: { outDir } });
const config = await readFile(
  new URL('../../deploy/azure/staticwebapp.config.json', import.meta.url),
  'utf8',
);
const { routes, navigationFallback, responseOverrides, globalHeaders } =
  JSON.parse(config);

assert.equal(navigationFallback, undefined);
assert.equal(responseOverrides, undefined);
assert.equal(globalHeaders['Cache-Control'], 'no-store');
assert.ok(
  Object.keys(globalHeaders).every(
    (name) => !name.toLowerCase().startsWith('access-control-'),
  ),
);

const expected = new Set([
  'index.html',
  '404.html',
  'favicon.svg',
  'retailflow.svg',
]);
for (const { route, rewrite, headers } of routes) {
  assert.match(route, /^\/(?:[a-z-]+\/)*[a-z-]+(?:\/\*)?(?:\.html)?$/);
  assert.doesNotMatch(route, /^\/(?:api|assets|sample)(?:\/|$)/);
  if (rewrite) {
    assert.match(rewrite, /^\/(?:[a-z-]+\/)*[a-z-]+\.html$/);
    expected.add(rewrite.slice(1));
    if (rewrite === '/private.html') {
      assert.equal(headers?.['X-Robots-Tag'], 'noindex', route);
    }
  }
}

// Fail closed on unexpected artifacts such as .env files, maps or source files.
for (const entry of await readdir(dist, {
  recursive: true,
  withFileTypes: true,
})) {
  const name = relative(outDir, `${entry.parentPath}/${entry.name}`).replaceAll(
    '\\',
    '/',
  );
  if (entry.isDirectory() && ['assets', 'demo'].includes(name)) continue;
  if (entry.isFile() && expected.delete(name)) continue;
  assert.ok(
    entry.isFile() && /^assets\/\w[\w.-]*-[\w-]{8}\.(js|css)$/.test(name),
    `Unexpected Azure build artifact: ${name}`,
  );
}
assert.equal(
  expected.size,
  0,
  `Missing Azure artifact files: ${[...expected]}`,
);
await writeFile(new URL('staticwebapp.config.json', dist), config);
console.log(`Prepared Azure Static Web Apps artifact in frontend/${output}.`);
