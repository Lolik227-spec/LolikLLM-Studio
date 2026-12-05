// Quality suite: model writes code, we execute it against tests. Measures pass@1 on local tasks.
// Usage: node benchmarks/quality/run.mjs --url http://127.0.0.1:8080/v1 --model ornith --out results/quality.json
import { writeFileSync, mkdirSync, writeFileSync as wf, rmSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { join } from 'node:path';
import { tmpdir } from 'node:os';

const argv = Object.fromEntries(process.argv.slice(2).reduce((a, v, i, arr) => {
  if (v.startsWith('--')) a.push([v.slice(2), arr[i + 1] && !arr[i + 1].startsWith('--') ? arr[i + 1] : 'true']);
  return a;
}, []));
const URL_BASE = argv.url ?? 'http://127.0.0.1:8080/v1';
const MODEL = argv.model ?? 'local';
const OUT = argv.out ?? 'results/quality.json';
const TMP = join(tmpdir(), `lolik-q-${process.pid}`);

const TASKS = [
  {
    id: 'py_semver', lang: 'python',
    prompt: 'Write Python: parse_semver(s) -> (major, minor, patch, prerelease|None, build|None). Raise ValueError on invalid. Only code, no markdown.',
    test: 'assert parse_semver("1.2.3")==(1,2,3,None,None)\nassert parse_semver("1.2.3-rc.1+b5")==(1,2,3,"rc.1","b5")\ntry:\n    parse_semver("1.2"); raise SystemExit("should fail")\nexcept ValueError: pass\nprint("OK")\n',
  },
  {
    id: 'py_lines', lang: 'python',
    prompt: 'Write Python split_lines(text) that splits on \\n and \\r\\n, keeps empty trailing line only once, and never returns None. Only code.',
    test: 'assert split_lines("a\\r\\nb\\n")==["a","b",""]\nassert split_lines("")==[""]\nassert split_lines("a")==["a"]\nprint("OK")\n',
  },
  {
    id: 'js_debounce', lang: 'javascript',
    prompt: 'Write JS debounce(fn, ms): returns wrapped function, cancels previous timer, forwards this and args, exposes .cancel(). Only code.',
    test: 'let n=0; const f=debounce(()=>n++,20); f(); f(); f();\nsetTimeout(()=>{ if(n!==1) throw new Error("expected 1 got "+n); console.log("OK"); },60);\n',
  },
  {
    id: 'js_group', lang: 'javascript',
    prompt: 'Write JS groupBy(arr, keyFn) returning an object with arrays, no external libs, handles numeric keys. Only code.',
    test: 'const g=groupBy([{k:"a",v:2},{k:"a",v:1},{k:"b",v:3}],x=>x.k);\nif(g.a.length!==2) throw new Error("bad");\nconsole.log("OK");\n',
  },
  {
    id: 'cpp_trim', lang: 'cpp',
    prompt: 'Write C++17 std::string trim(const std::string&) removing leading/trailing whitespace, plus main() printing [trim("  hi  ")]. Only code.',
    test: null,
    expect: /\[hi\]/,
  },
  {
    id: 'py_fix', lang: 'python',
    prompt: 'Fix: def avg(xs): return sum(xs)/len(xs) so it returns 0.0 for empty input and still works for non-empty. Only code.',
    test: 'assert avg([])==0.0\nassert avg([1,2,3])==2.0\nprint("OK")\n',
  },
];

function extractCode(text, lang) {
  const fence = text.match(new RegExp('```(?:' + lang + ')?\\s*([\\s\\S]*?)```'));
  let code = fence ? fence[1] : text;
  if (lang === 'python') code = code.replace(/^\s*def /m, 'def ');
  return code;
}

async function gen(prompt) {
  const res = await fetch(`${URL_BASE}/chat/completions`, {
    method: 'POST', headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ model: MODEL, messages: [{ role: 'user', content: prompt }], temperature: 0, max_tokens: 700, stream: false }),
  });
  if (!res.ok) throw new Error('HTTP ' + res.status);
  const j = await res.json();
  return j.choices?.[0]?.message?.content ?? '';
}

mkdirSync(TMP, { recursive: true });
const results = [];
for (const t of TASKS) {
  let ok = false, err = null, code = '';
  try {
    code = extractCode(await gen(t.prompt), t.lang);
    if (t.lang === 'python') {
      wf(join(TMP, 't.py'), code + '\n' + t.test);
      execFileSync('python', [join(TMP, 't.py')], { timeout: 20000, encoding: 'utf8' });
    } else if (t.lang === 'javascript') {
      wf(join(TMP, 't.mjs'), code + '\n' + t.test);
      execFileSync('node', [join(TMP, 't.mjs')], { timeout: 20000, encoding: 'utf8' });
    } else {
      ok = t.expect.test(code);
    }
    if (t.lang === 'python' || t.lang === 'javascript') ok = true;
  } catch (e) {
    err = String(e.message).slice(0, 400);
    ok = false;
  }
  results.push({ id: t.id, ok, err, chars: code.length });
  console.log(`${t.id}: ${ok ? 'PASS' : 'FAIL'}${err ? ' — ' + err.split('\n')[0] : ''}`);
}
const passed = results.filter((r) => r.ok).length;
const summary = { model: MODEL, url: URL_BASE, ts: new Date().toISOString(), passed, total: results.length, score: passed / results.length, results };
mkdirSync('results', { recursive: true });
writeFileSync(OUT, JSON.stringify(summary, null, 2));
try { rmSync(TMP, { recursive: true, force: true }); } catch {}
console.log(`QUALITY ${passed}/${results.length}`);
