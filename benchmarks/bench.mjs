// LolikLLM benchmark harness. Node >= 20. No dependencies.
// Usage: node benchmarks/bench.mjs --url http://127.0.0.1:8080/v1 --model ornith --profile baseline
//        [--tokens 96] [--repeat 2] [--suite code,dialog,fix] [--ctx 4096] [--out results/bench-x.json]
import { writeFileSync, mkdirSync, appendFileSync } from 'node:fs';
import { dirname } from 'node:path';

const argv = Object.fromEntries(process.argv.slice(2).reduce((acc, v, i, a) => {
  if (v.startsWith('--')) acc.push([v.slice(2), a[i + 1] && !a[i + 1].startsWith('--') ? a[i + 1] : 'true']);
  return acc;
}, []));

const URL_BASE = argv.url ?? 'http://127.0.0.1:8080/v1';
const MODEL = argv.model ?? 'local';
const PROFILE = argv.profile ?? 'default';
const MAXTOK = parseInt(argv.tokens ?? '96', 10);
const REPEAT = parseInt(argv.repeat ?? '1', 10);
const SUITES = (argv.suite ?? 'dialog,code').split(',');
const KEY = argv.key ?? process.env.LOLIK_API_KEY ?? null;
const AUTH = KEY ? { authorization: `Bearer ${KEY}` } : {};

const PROMPTS = {
  dialog: 'Explain in plain language why multiplying two 300-digit numbers by hand is slower than multiplying two 3-digit numbers, and what an algorithm designer does about it.',
  python: 'Write a Python function that parses a semver string into a tuple, with tests. Output only code.',
  cpp: 'Write a C++17 function that splits a UTF-8 string into lines, handling CRLF, with a small unit test. Output only code.',
  js: 'Write a TypeScript utility debounce<T extends (...a:any)=>any>(fn:T, ms:number) with correct types and a usage example. Output only code.',
  fix: 'This Python code fails on empty input:\n\ndef avg(xs):\n    return sum(xs) / len(xs)\n\nFix it and explain the failure in one sentence.',
  refactor: 'Rewrite this loop using a comprehension and keep behaviour identical:\n\nout = []\nfor x in data:\n    if x > 0:\n        out.append(x * 2)\n',
  tool: 'You have a tool get_weather(city). Call it for Paris and then answer briefly.',
};

async function streamChat(prompt, { jsonSchema = null } = {}) {
  const body = {
    model: MODEL,
    messages: [{ role: 'user', content: prompt }],
    max_tokens: MAXTOK,
    temperature: 0,
    top_p: 1,
    stream: true,
    stream_options: { include_usage: true },
  };
  if (jsonSchema) {
    body.response_format = { type: 'json_schema', json_schema: { name: 'x', schema: jsonSchema } };
  }
  const t0 = performance.now();
  const res = await fetch(`${URL_BASE}/chat/completions`, {
    method: 'POST',
    headers: { 'content-type': 'application/json', ...AUTH },
    body: JSON.stringify(body),
  });
  if (!res.ok || !res.body) throw new Error(`HTTP ${res.status}: ${(await res.text()).slice(0, 300)}`);

  const reader = res.body.getReader();
  const dec = new TextDecoder();
  let buf = '', ttft = null, text = '', ntok = 0, usage = null, lastT = null;
  let firstChunkT = null;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    buf += dec.decode(value, { stream: true });
    let idx;
    while ((idx = buf.indexOf('\n')) >= 0) {
      const line = buf.slice(0, idx).trim();
      buf = buf.slice(idx + 1);
      if (!line.startsWith('data:')) continue;
      const payload = line.slice(5).trim();
      if (payload === '[DONE]') continue;
      let j; try { j = JSON.parse(payload); } catch { continue; }
      const d = j.choices?.[0]?.delta;
      if (d?.content) { text += d.content; ntok++; if (ttft === null) ttft = performance.now() - t0; }
      if (j.usage) usage = j.usage;
      if (j.timings) lastT = j.timings;
    }
  }
  const totalMs = performance.now() - t0;
  const promptT = usage?.prompt_tokens ?? lastT?.prompt_n ?? 0;
  const genT = usage?.completion_tokens ?? lastT?.predicted_n ?? ntok;
  const decodeMs = ttft === null ? totalMs : totalMs - ttft;
  return {
    ttftMs: ttft, totalMs, promptTokens: promptT, genTokens: genT,
    prefillTps: lastT?.prompt_per_second ?? (promptT && ttft ? promptT / (ttft / 1000) : null),
    decodeTps: genT > 1 && decodeMs > 0 ? (genT - 1) / (decodeMs / 1000) : null,
    timings: lastT ?? null, chars: text.length, sample: text.slice(0, 160),
  };
}

function stats(xs) {
  const v = xs.filter((x) => typeof x === 'number' && isFinite(x)).sort((a, b) => a - b);
  if (!v.length) return null;
  const q = (p) => v[Math.min(v.length - 1, Math.floor(p * (v.length - 1)))];
  return { n: v.length, min: v[0], median: q(0.5), max: v[v.length - 1], mean: v.reduce((a, b) => a + b, 0) / v.length };
}

const out = { profile: PROFILE, model: MODEL, url: URL_BASE, maxTokens: MAXTOK, ts: new Date().toISOString(), suites: {} };
for (const suite of SUITES) {
  const prompt = PROMPTS[suite];
  if (!prompt) { console.warn('unknown suite', suite); continue; }
  const runs = [];
  for (let r = 0; r < REPEAT; r++) {
    try {
      const t = await streamChat(prompt);
      runs.push(t);
      console.log(`[${suite}] ${r + 1}/${REPEAT} decode=${t.decodeTps?.toFixed(2) ?? 'n/a'} t/s prefill=${t.prefillTps?.toFixed(0) ?? 'n/a'} ttft=${t.ttftMs?.toFixed(0) ?? 'n/a'}ms tokens=${t.genTokens}`);
    } catch (e) {
      console.error(`[${suite}] run failed:`, e.message);
      runs.push({ error: String(e.message) });
      break;
    }
  }
  out.suites[suite] = {
    runs,
    decodeTps: stats(runs.map((r) => r.decodeTps)),
    prefillTps: stats(runs.map((r) => r.prefillTps)),
    ttftMs: stats(runs.map((r) => r.ttftMs)),
  };
}

const outPath = argv.out ?? `results/bench-${PROFILE.replace(/[^a-z0-9_-]/gi, '_')}-${Date.now()}.json`;
mkdirSync(dirname(outPath), { recursive: true });
writeFileSync(outPath, JSON.stringify(out, null, 2));
console.log('written', outPath);
const summary = Object.entries(out.suites).map(([k, v]) => `${k}: ${v.decodeTps?.median?.toFixed(2) ?? 'n/a'} t/s`).join(' | ');
console.log('SUMMARY', summary);
