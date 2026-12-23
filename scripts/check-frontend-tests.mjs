import assert from 'node:assert/strict';
import { globSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const frontend = fileURLToPath(new URL('../frontend/', import.meta.url));

export const requiredJourneys = [
  ['catalog.stack.ts', 'MFA admin creates a product and a manager receives its first delivery'],
  ['orders.stack.ts', 'manager signs in, confirms a two-line order and verifies inventory and sales'],
  ['orders.stack.ts', 'cancellation releases a hold without changing on-hand stock or recording a sale'],
  ['orders.stack.ts', 'insufficient stock rejects the entire cart and preserves the entered quantities'],
  ['orders.stack.ts', 'viewer cannot receive stock even when submitting the action directly'],
  ['orders.stack.ts', 'associate corrects a cart, recovers a lost response, confirms and cancels separate orders'],
];

export function verifyTests(suite, report) {
  if (suite === 'vitest') {
    const cases = report.testResults.flatMap((file) => file.assertionResults);
    assert.ok(report.success && cases.length > 0, 'No successful Vitest suite');
    const sources = globSync('src/**/*.test.{ts,tsx}', { cwd: frontend });
    assert.ok(sources.length > 0, 'No Vitest source files');
    const files = new Set();
    for (const file of report.testResults) {
      assert.ok(file.status === 'passed' && file.assertionResults.length > 0, file.name);
      files.add(resolve(frontend, file.name));
    }
    for (const source of sources) {
      assert.ok(files.has(resolve(frontend, source)), 'Missing Vitest file ' + source);
    }
    assert.equal(report.numPassedTestSuites, report.numTotalTestSuites);
    assert.equal(report.numPassedTests, report.numTotalTests);
    assert.equal(report.numPassedTests, cases.length);
    assert.ok(cases.every((test) => test.status === 'passed'), 'Non-passing Vitest case');
    return cases.length;
  }

  // Keep a filtered run from silently dropping a project or a mandatory journey.
  assert.ok(suite === 'browser' || suite === 'stack', 'Unknown test suite');
  const required = suite === 'stack'
    ? requiredJourneys.map(([file, title]) => file + ': ' + title)
    : ['accessibility.spec.ts', 'app.spec.ts', 'auth.spec.ts', 'demo.spec.ts', 'public.spec.ts'];
  assert.equal(report.errors.length, 0);
  const passed = new Set();
  let count = 0;
  function inspect(group) {
    for (const spec of group.specs) {
      for (const test of spec.tests) {
        const file = spec.file.split(/[\\/]/).pop();
        if (suite === 'browser') {
          assert.equal(test.projectName, file === 'auth.spec.ts' ? 'chromium-auth' : 'chromium');
        }
        assert.equal(test.status, 'expected', spec.title);
        assert.equal(test.expectedStatus, 'passed', spec.title);
        assert.equal(test.results.length, 1, spec.title);
        assert.equal(test.results[0].status, 'passed', spec.title);
        passed.add(suite === 'stack' ? file + ': ' + spec.title : file);
        count++;
      }
    }
    group.suites?.forEach(inspect);
  }
  report.suites.forEach(inspect);
  for (const key of required) assert.ok(passed.has(key), 'Missing tests from ' + key);
  assert.equal(report.stats.expected, count);
  assert.equal(report.stats.skipped + report.stats.unexpected + report.stats.flaky, 0);
  return count;
}

if (import.meta.main) {
  const [, , suite, path] = process.argv;
  const count = verifyTests(suite, JSON.parse(readFileSync(path, 'utf8')));
  console.log(`${suite} verified ${count} passing tests.`);
}
