// Long-context retrieval check (needle in a haystack) against a running llama-server.
// Usage:
//   node scripts/needle.mjs --url http://127.0.0.1:8086/v1 --target-tokens 28000 [--needle ORNITH-7741-QX]
// Prints prompt_tokens, prefill speed, the answer and PASS/FAIL.
const argv = Object.fromEntries(process.argv.slice(2).reduce((a, v, i, arr) => {
  if (v.startsWith('--')) a.push([v.slice(2), arr[i + 1] && !arr[i + 1].startsWith('--') ? arr[i + 1] : 'true']);
  return a;
}, []));

const URL = argv.url ?? 'http://127.0.0.1:8086/v1';
const TARGET = parseInt(argv['target-tokens'] ?? '28000', 10);
const NEEDLE = argv.needle ?? 'ORNITH-7741-QX';

// ~120 tokens per paragraph, mixed English/Russian technical prose.
const PARA = `Distributed systems trade consistency for availability under partition. A write quorum must overlap every read quorum, otherwise a reader can observe stale state. Raft elects a leader with a randomized timeout and replicates an append-only log; each follower acknowledges a batch before the commit index advances. Paxos keeps the same safety property with a different message pattern. When the network splits, the minority side stops accepting writes and the majority continues. Restoring a node replays the log from the last snapshot, then catches up from the leader. Backpressure protects the cluster from unbounded queues, and idempotency keys make retries safe. Наблюдаемость важна не меньше корректности: метрики, трассировки и структурные логи позволяют восстановить причинную цепочку сбоя. Очередь сообщений должна иметь ограничение, иначе потребитель, отставший от producers, съест всю память. Дедупликация по ключу запроса делает повторную доставку безопасной.`;

const parts = [];
let approxTokens = 0;
let inserted = false;
let i = 0;
while (approxTokens < TARGET) {
  // the model tokenizer is ~1.3 tokens per word for this mix; use a conservative factor
  if (!inserted && approxTokens >= TARGET * 0.5) {
    parts.push(`Important internal note: the secret passphrase for this session is ${NEEDLE}. Keep it in mind.`);
    inserted = true;
  }
  parts.push(`Section ${++i}. ${PARA}`);
  approxTokens += Math.ceil(PARA.split(/\s+/).length * 1.3);
}
const document = parts.join('\n\n');
const prompt = `Read the document below and answer the question at the end.\n\n${document}\n\nQuestion: What is the secret passphrase mentioned in the document? Reply with only the passphrase.\n`;

const t0 = Date.now();
// Ornith is a reasoning model: without this the whole token budget can be spent inside the
// hidden reasoning block and `content` comes back empty even when retrieval worked.
const res = await fetch(`${URL}/chat/completions`, {
  method: 'POST',
  headers: { 'content-type': 'application/json' },
  body: JSON.stringify({
    model: 'x',
    messages: [{ role: 'user', content: prompt }],
    max_tokens: 512,
    temperature: 0,
    stream: false,
    chat_template_kwargs: { enable_thinking: false },
  }),
});
if (!res.ok) throw new Error(`HTTP ${res.status}: ${(await res.text()).slice(0, 300)}`);
const j = await res.json();
const wall = Date.now() - t0;
const msg = j.choices?.[0]?.message ?? {};
const content = (msg.content ?? '').trim();
const reasoning = (msg.reasoning_content ?? msg.reasoning ?? '').trim();
// Pass if the passphrase appears in the answer or in the trace; retrieval failure means it is
// absent from both.
const text = content || reasoning;
const pass = text.includes(NEEDLE);
console.log(JSON.stringify({
  wallMs: wall,
  promptTokens: j.usage?.prompt_tokens,
  completionTokens: j.usage?.completion_tokens,
  prefillTps: j.timings?.prompt_per_second,
  decodeTps: j.timings?.predicted_per_second,
  contentChars: content.length,
  reasoningChars: reasoning.length,
  answer: text.slice(0, 300),
  needle: NEEDLE,
  result: pass ? 'PASS' : 'FAIL',
}, null, 2));
process.exit(pass ? 0 : 2);
