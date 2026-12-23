import http from 'k6/http';
import exec from 'k6/execution';
import { Counter, Rate, Trend } from 'k6/metrics';
import { sleep } from 'k6';
import {
  profiles,
  requestFor,
  selectOperation,
  failureReason,
  soak,
} from './workload.mjs';

const phase = __ENV.RF_LOAD_PHASE;
const base = __ENV.RF_LOAD_API;
const token = __ENV.RF_LOAD_TOKEN;
const run = __ENV.RF_LOAD_RUN;
if (
  !/^http:\/\/127\.0\.0\.1:\d+$/.test(base) ||
  !token ||
  !/^[0-9a-f]{32}$/.test(run) ||
  !Object.keys(profiles).includes(phase)
) {
  throw new Error('Use scripts/k6.ps1 with a fresh disposable host.');
}
const profile =
  phase === 'soak' ? soak(Number(__ENV.RF_SOAK_MINUTES)) : profiles[phase];
const { rates, seconds, stages } = profile;
const operations = profile.operations || Object.keys(rates);
const expectedConflicts = new Counter('expected_stock_conflicts');
const unexpectedConflicts = new Counter('unexpected_conflicts');
const httpConflict = http.expectedStatuses(409);
const httpCreated = http.expectedStatuses(201);
const httpRead = http.expectedStatuses(200);
const scenarios = {};
const thresholds = {
  dropped_iterations: ['count==0'],
  unexpected: ['rate<0.01'],
};
const latency = new Trend('client_ms', true);
const attempts = new Counter('issued');
const completed = new Counter('completed');
const failures = new Rate('unexpected');
const created = new Counter('created');
const errors = new Counter('error_count');
const statuses = new Counter('responses');
const outcomes = {};
for (const outcome of [
  '200',
  '201',
  '409',
  '429',
  '5xx',
  'transport',
  'other',
  'invalid_body',
]) {
  outcomes[outcome] = new Counter('outcome_' + outcome);
}
const metrics = {};
let scheduled = null;

if (stages) {
  scenarios[phase] = {
    executor: 'ramping-vus',
    startVUs: 1,
    stages,
    gracefulRampDown: '8s',
    gracefulStop: '10s',
  };
  thresholds.expected_stock_conflicts = ['count>0'];
  thresholds.shortage_errors = ['count==0'];
  thresholds.unexpected_conflicts = ['count==0'];
  thresholds.unexpected =
    phase === 'smoke'
      ? ['rate==0']
      : [
          'rate<0.01',
          { threshold: 'rate<0.05', abortOnFail: true, delayAbortEval: '10s' },
        ];
} else {
  scheduled = 0;
  for (const [name, rate] of Object.entries(rates)) {
    const planned = rate * seconds;
    scheduled += planned;
    scenarios[name] = {
      executor: 'constant-arrival-rate',
      rate,
      timeUnit: '1s',
      duration: seconds + 's',
      preAllocatedVUs: rate * 2,
      maxVUs: rate * 5,
      gracefulStop: '10s',
    };
    thresholds[name + '_requests'] = ['count==' + planned];
  }
  thresholds.issued =
    thresholds.completed =
    thresholds.http_reqs =
      ['count==' + scheduled];
}
for (const name of operations) {
  metrics[name] = {
    time: new Trend(name + '_ms', true),
    count: new Counter(name + '_requests'),
    errors: new Counter(name + '_errors'),
  };
  if (stages) thresholds[name + '_requests'] = ['count>0'];
  if (phase !== 'warmup' && phase !== 'smoke')
    thresholds[name + '_ms'] = [
      'p(95)<=' + (name === 'create' || name === 'shortage' ? 750 : 300),
    ];
}

export const options = {
  scenarios,
  thresholds,
  maxRedirects: 0,
  systemTags: [
    'name',
    'method',
    'scenario',
    'status',
    'error_code',
    'expected_response',
  ],
  summaryTrendStats: ['p(50)', 'p(95)', 'p(99)', 'max'],
};

export default function () {
  const started = Date.now();
  const iteration = exec.scenario.iterationInTest;
  const { operation: op, index } = stages
    ? selectOperation(iteration)
    : { operation: exec.scenario.name, index: iteration };
  if (!stages && index >= rates[op] * seconds) return;
  const req = requestFor(op, index, run + '-' + phase);
  const headers = {
    Authorization: 'Bearer ' + token,
    Accept: 'application/json',
  };
  if (req.key) {
    headers['Idempotency-Key'] = req.key;
    headers['Content-Type'] = 'application/json';
  }
  const body = req.body ? JSON.stringify(req.body) : null;
  const params = {
    headers,
    tags: { name: op },
    timeout: '5s',
    redirects: 0,
    responseCallback:
      op === 'shortage' ? httpConflict : req.key ? httpCreated : httpRead,
  };
  const url = base + '/api/v1' + req.path;
  const method = req.key ? 'POST' : 'GET';
  attempts.add(1);
  const start = Date.now();
  const response = http.request(method, url, body, params);
  const elapsed = Date.now() - start;
  latency.add(elapsed);
  metrics[op].time.add(elapsed);
  const status = response.status;
  const reason = failureReason(op, req, response);
  const stockConflict = op === 'shortage' && !reason;
  expectedConflicts.add(stockConflict ? 1 : 0);
  unexpectedConflicts.add(status === 409 && !stockConflict ? 1 : 0);
  if (req.key) created.add(status === 201 ? 1 : 0);
  const outcome =
    status === 0
      ? 'transport'
      : status >= 500
        ? '5xx'
        : [200, 201, 409, 429].includes(status)
          ? String(status)
          : 'other';
  outcomes[outcome].add(1);
  if (reason === 'body') outcomes.invalid_body.add(1);
  statuses.add(1, { outcome: String(status) });
  failures.add(!!reason);
  errors.add(reason ? 1 : 0, { reason: reason || 'ok' });
  metrics[op].errors.add(reason ? 1 : 0);
  metrics[op].count.add(1);
  completed.add(1);
  // Pace virtual users from the start of each iteration. No retries or catch-up bursts.
  if (stages)
    sleep(Math.max(0, profile.paceMs - (Date.now() - started)) / 1000);
}

export function handleSummary(data) {
  const count = (name) => data.metrics[name]?.values.count ?? 0;
  const elapsed = data.state.testRunDurationMs / 1000;
  const byOperation = {};
  const httpOutcomes = {};
  for (const key of Object.keys(outcomes))
    httpOutcomes[key] = count('outcome_' + key);
  for (const name of operations) {
    const n = count(name + '_requests');
    byOperation[name] = {
      planned: stages ? null : rates[name] * seconds,
      completed: n,
      requestsPerSecond: n / elapsed,
      errors: count(name + '_errors'),
      clientMs: data.metrics[name + '_ms']?.values,
    };
  }
  const failed = [];
  for (const [metric, info] of Object.entries(data.metrics)) {
    for (const [condition, verdict] of Object.entries(info.thresholds || {})) {
      if (!verdict.ok) failed.push(metric + ': ' + condition);
    }
  }
  const summary = {
    phase,
    seconds,
    elapsed,
    scenarios,
    targetPeakVUs: profile.peak,
    paceMs: profile.paceMs,
    sampledPeakVUs: data.metrics.vus?.values.max,
    scheduled,
    httpRequests: count('http_reqs'),
    expectedStockConflicts: count('expected_stock_conflicts'),
    unexpectedConflicts: count('unexpected_conflicts'),
    issued: count('issued'),
    completed: count('completed'),
    dropped: count('dropped_iterations'),
    created: count('created'),
    requestsPerSecond: count('completed') / elapsed,
    errors: count('error_count'),
    errorRate: data.metrics.unexpected?.values.rate,
    clientMs: data.metrics.client_ms?.values,
    httpOutcomes,
    operations: byOperation,
    failed,
  };
  return {
    [phase + '.json']: JSON.stringify(summary, null, 2) + '\n',
    [phase + '-metrics.json']: JSON.stringify(data.metrics, null, 2) + '\n',
    stdout:
      phase +
      ' completed=' +
      summary.completed +
      ' errors=' +
      summary.errors +
      ' dropped=' +
      summary.dropped +
      ' failed thresholds=' +
      failed.join(', ') +
      '\n',
  };
}
