import { readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const directory = process.argv[2];
const files = readdirSync(directory).filter(file => file.endsWith('-summary.json'));
if (files.length !== 8) throw new Error(`Expected 8 complete phases, got ${files.length}`);
const phases = files.map(file => {
  const phase = JSON.parse(readFileSync(join(directory, file), 'utf8'));
  const requests = readFileSync(join(directory, `${phase.phase}-requests.jsonl`), 'utf8').trim().split(/\r?\n/).map(line => JSON.parse(line));
  if (requests.length !== phase.requests || phase.errors !== 0 || requests.some(request => request.status !== 200)) {
    throw new Error(`Incomplete or failed requests in ${phase.phase}`);
  }
  return { ...phase, samples: requests };
});

const totals = (rows, select) => rows.reduce((total, row) => total + select(row), 0);
const round = number => Math.round(number * 1000) / 1000;
const counters = text => ({ cpuUsec: Number(text.match(/^usage_usec (\d+)$/m)[1]), memoryBytes: Number(text.match(/\n(\d+)$/)[1]) });
const info = (text, name) => Number(text.match(new RegExp(`^${name}:(\\d+)`, 'm'))[1]);
function percentiles(samples) {
  const values = samples.map(row => row.durationMs).sort((left, right) => left - right);
  const at = probability => round(values[Math.ceil(values.length * probability) - 1]);
  return { p50: at(.50), p95: at(.95), p99: at(.99) };
}

function summarize(rows) {
  const requestCount = totals(rows, phase => phase.requests);
  const elapsed = totals(rows, phase => phase.elapsedSeconds);
  const details = totals(rows, phase => phase.detailRequests);
  const detailReads = totals(rows, phase => phase.detailsSql);
  const samples = rows.flatMap(phase => phase.samples);
  return {
    requests: requestCount, elapsedSeconds: round(elapsed), throughput: round(requestCount / elapsed),
    all: percentiles(samples), detail: percentiles(samples.filter(row => row.route === 'detail')),
    list: percentiles(samples.filter(row => row.route === 'list')),
    effectiveHitPercent: rows[0].enabled ? round(100 * (details - detailReads) / details) : null,
    detailReads, detailRequests: details, listReads: totals(rows, phase => phase.listSql),
    authorizationReads: totals(rows, phase => phase.authSql),
    processCpuMsPer1000: round(1000 * totals(rows, phase => phase.processCpuMs) / requestCount),
    processMemoryAfterMiB: round(totals(rows, phase => phase.processMemoryAfter) / rows.length / 2 ** 20),
    postgresCpuMsPer1000: round(totals(rows, phase => counters(phase.after.postgresCgroup).cpuUsec - counters(phase.before.postgresCgroup).cpuUsec) / requestCount),
    redisCpuMsPer1000: round(totals(rows, phase => counters(phase.after.redisCgroup).cpuUsec - counters(phase.before.redisCgroup).cpuUsec) / requestCount),
    postgresMemoryAfterMiB: round(totals(rows, phase => counters(phase.after.postgresCgroup).memoryBytes) / rows.length / 2 ** 20),
    redisMemoryAfterMiB: round(totals(rows, phase => counters(phase.after.redisCgroup).memoryBytes) / rows.length / 2 ** 20),
    redisUsedMemoryAfterMiB: round(totals(rows, phase => info(phase.after.redisMemory, 'used_memory')) / rows.length / 2 ** 20)
  };
}

const result = {};
const trace = phase => JSON.stringify(phase.samples.map(({ index, worker, route, hot, store, product }) => [index, worker, route, hot, store, product]));
for (const workload of ['hot', 'wide']) {
  const group = phases.filter(phase => phase.workload === workload);
  const [reference] = group;
  if (group.length !== 4 || group.some(phase => trace(phase) !== trace(reference))) {
    throw new Error(`Mismatched or incomplete ${workload} request traces`);
  }
  const off = summarize(group.filter(phase => !phase.enabled));
  const on = summarize(group.filter(phase => phase.enabled));
  result[workload] = { off, on, paired: group.map(phase => ({ phase: phase.phase, ...summarize([phase]) })),
    changePercent: {
      throughput: round(100 * (on.throughput / off.throughput - 1)),
      detailP95: round(100 * (on.detail.p95 / off.detail.p95 - 1)),
      detailP99: round(100 * (on.detail.p99 / off.detail.p99 - 1)),
      postgresCpu: round(100 * (on.postgresCpuMsPer1000 / off.postgresCpuMsPer1000 - 1)),
      postgresCatalogReads: round(100 * ((on.detailReads + on.listReads) / (off.detailReads + off.listReads) - 1))
    }
  };
}
writeFileSync(join(directory, 'comparison.json'), JSON.stringify(result, null, 2) + '\n');
for (const [workload, { off, on, changePercent, paired }] of Object.entries(result)) {
  console.log(JSON.stringify({ workload, off, on, changePercent, paired: paired.map(({ phase, throughput, detail }) => ({ phase, throughput, detail })) }));
}
