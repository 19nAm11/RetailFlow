import assert from 'node:assert/strict';
import { globSync } from 'node:fs';
import test from 'node:test';
import { requiredJourneys, verifyTests } from '../../scripts/check-frontend-tests.mjs';

test('Vitest must report passing cases with matching totals', () => {
  const result = { status: 'passed' };
  const sources = globSync('src/**/*.test.{ts,tsx}', { cwd: new URL('../../frontend/', import.meta.url) });
  const report = {
    success: true, numTotalTests: sources.length, numPassedTests: sources.length,
    testResults: sources.map((name) => ({ name, status: 'passed', assertionResults: [result] })),
  };
  assert.equal(verifyTests('vitest', report), sources.length);
  assert.throws(() => verifyTests('vitest', {
    ...report, testResults: report.testResults.slice(1),
    numPassedTests: sources.length - 1, numTotalTests: sources.length - 1,
  }), /Missing Vitest file/);
  for (result.status of ['skipped', 'failed', 'todo']) {
    assert.throws(() => verifyTests('vitest', report));
  }
  assert.throws(() => verifyTests('vitest', { ...report, testResults: [] }));
});

test('Playwright must run all mandatory files with no retries, expected failures or skips', () => {
  const attempt = { status: 'passed' };
  const run = { status: 'expected', expectedStatus: 'passed', results: [attempt] };
  const specs = requiredJourneys.map(([file, title]) => ({ file, title, tests: [run] }));
  const report = {
    stats: { expected: specs.length, skipped: 0, unexpected: 0, flaky: 0 },
    errors: [], suites: [{ specs: [], suites: [{ specs }] }],
  };
  const check = () => verifyTests('stack', report);
  assert.equal(check(), 6);
  run.results.push(attempt);
  assert.throws(check);
  run.results.pop();
  run.expectedStatus = attempt.status = 'failed';
  assert.throws(check);
  run.expectedStatus = attempt.status = 'passed';
  run.status = 'skipped';
  assert.throws(check);
  run.status = 'expected';
  // A valid total and both files cannot substitute for the denied-write journey.
  specs.splice(specs.findIndex((spec) => spec.title.startsWith('viewer cannot')), 1);
  report.stats.expected = specs.length;
  assert.throws(check, /viewer cannot/);
});
