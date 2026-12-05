// Verifies that a growing conversation reuses the cached prefix instead of re-prefilling it.
// Usage: node scripts/prefix_reuse.mjs --url http://127.0.0.1:8090/v1 [--prefix-tokens 3000]
// Exits 0 when the second request reports a reused prefix (cache_n or cached_tokens > 0).
const argv = Object.fromEntries(process.argv.slice(2).reduce((a, v, i, arr) => {
  if (v.startsWith('--')) a.push([v.slice(2), arr[i + 1] && !arr[i + 1].startsWith('--') ? arr[i + 1] : 'true']);
  return a;
}, []));

const URL = argv.url ?? 'http://127.0.0.1:8090/v1';
const TARGET = parseInt(argv['prefix-tokens'] ?? '3000', 10);

const PARA = 'The build pipeline compiles the project, runs the unit tests, packages the artifacts and publishes the release notes. ' +
  'Each stage reports structured logs, and a failed stage stops the pipeline before artifacts are published. ' +
  'Сборка запускается из каталога проекта и использует кэш зависимостей, чтобы не скачивать пакеты повторно. ' +
  'Если тест падает, публикация блокируется и разработчик получает ссылку на отчёт.';

const parts = [];
let approx = 0;
for (let i = 1; approx < TARGET; i++) {
  parts.push(`${i}. ${PARA}`);
  approx += Math.ceil(PARA.split(/\s+/).length * 1.3);
}
const context = parts.join('\n');

const system = {
  role: 'system',
  content: `You are a senior engineer. Use the following project knowledge base when answering.\n\n${context}`,
};
const messages1 = [system, { role: 'user', content: 'In one short sentence: what happens when a stage fails?' }];

async function chat(messages) {
  const res = await fetch(`${URL}/chat/completions`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ model: 'x', messages, max_tokens: 64, temperature: 0 }),
  });
  if (!res.ok) throw new Error(`HTTP ${res.status}: ${(await res.text()).slice(0, 400)}`);
  return res.json();
}

const t1 = Date.now();
const r1 = await chat(messages1);
const ms1 = Date.now() - t1;

const messages2 = [
  ...messages1,
  { role: 'assistant', content: r1.choices?.[0]?.message?.content ?? '' },
  { role: 'user', content: 'And in one short sentence: who gets notified?' },
];
const t2 = Date.now();
const r2 = await chat(messages2);
const ms2 = Date.now() - t2;

const info = {
  first: {
    wallMs: ms1,
    promptTokens: r1.usage?.prompt_tokens,
    promptTps: r1.timings?.prompt_per_second,
    cacheN: r1.timings?.cache_n,
    cachedTokens: r1.usage?.prompt_tokens_details?.cached_tokens,
  },
  second: {
    wallMs: ms2,
    promptTokens: r2.usage?.prompt_tokens,
    promptN: r2.timings?.prompt_n,
    promptTps: r2.timings?.prompt_per_second,
    cacheN: r2.timings?.cache_n,
    cachedTokens: r2.usage?.prompt_tokens_details?.cached_tokens,
    decodeTps: r2.timings?.predicted_per_second,
  },
};
const reused = Math.max(info.second.cacheN ?? 0, info.second.cachedTokens ?? 0);
console.log(JSON.stringify({ ...info, reusedTokens: reused, result: reused > 0 ? 'PASS' : 'FAIL' }, null, 2));
process.exit(reused > 0 ? 0 : 2);
