import assert from 'node:assert/strict';
import { globSync } from 'node:fs';
import test from 'node:test';
import { azureJourneys, requiredJourneys, summarizeTests, verifyTests } from '../../scripts/check-frontend-tests.mjs';

test('the emulator cannot silently filter out a protected journey or retry it', () => {
  const run = { status: 'expected', expectedStatus: 'passed', results: [{ status: 'passed' }] };
  const specs = azureJourneys.map(([file, title]) => ({ file, title, tests: [run] }));
  const report = { errors: [], suites: [{ specs }], stats: { expected: specs.length, skipped: 0, unexpected: 0, flaky: 0 } };
  assert.equal(verifyTests('azure', report), 8);
  run.results.push({ status: 'passed' });
  assert.throws(() => verifyTests('azure', report));
  run.results.pop();
  specs.splice(specs.findIndex(spec => spec.title.includes('403')), 1);
  report.stats.expected--;
  assert.throws(() => verifyTests('azure', report), /403/);
});

test('frontend artifacts contain only fixed counters, even for failed and missing reports', () => {
  const body = { token: 'private-marker', attachments: ['private-marker'] };
  const browser = { ...body, stats: { expected: 2, unexpected: 1, skipped: 0, flaky: 1, private: 'private-marker' } };
  assert.deepEqual(summarizeTests('browser', browser), { report: 'present', passed: 2, failed: 1, skipped: 0, flaky: 1 });
  const vitest = { ...body, numPassedTests: 4, numFailedTests: 1, numPendingTests: 0, numTodoTests: 0 };
  assert.deepEqual(summarizeTests('vitest', vitest), { report: 'present', passed: 4, failed: 1, skipped: 0, todo: 0 });
  assert.deepEqual(summarizeTests('stack', null), { report: 'missing' });
  assert.deepEqual(summarizeTests('stack', { ...browser, stats: { ...browser.stats, expected: 'private-marker' } }), { report: 'invalid' });
});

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
