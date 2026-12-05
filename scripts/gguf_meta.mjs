// Minimal GGUF v3 metadata reader: prints the keys we care about for the MoE offload arithmetic.
import { openSync, readSync, closeSync } from 'node:fs';

const path = process.argv[2];
if (!path) throw new Error('usage: node scripts/gguf_meta.mjs <model.gguf>');

const fd = openSync(path, 'r');
let pos = 0;
const buf = Buffer.alloc(8);
function u32() { readSync(fd, buf, 0, 4, pos); pos += 4; return buf.readUInt32LE(0); }
function u64() { readSync(fd, buf, 0, 8, pos); pos += 8; return Number(buf.readBigUInt64LE(0)); }
function str() { const n = u64(); const b = Buffer.alloc(n); readSync(fd, b, 0, n, pos); pos += n; return b.toString('utf8'); }
function skip(t) {
  // GGUF type enum: 0 u8,1 i8,2 u16,3 i16,4 u32,5 i32,6 f32,7 bool,8 string,9 array,10 u64,11 i64,12 f64
  const sizes = {0:1,1:1,2:2,3:2,4:4,5:4,6:4,7:1,10:8,11:8,12:8};
  if (t in sizes) { pos += sizes[t]; return; }
  if (t === 8) { str(); return; }
  if (t === 9) { const et = u32(); const n = u64(); for (let i=0;i<n;i++) skip(et); return; }
  throw new Error('unknown type ' + t);
}
function readVal(t) {
  if (t === 8) return str();
  if (t === 4) return u32();
  if (t === 5) return u32() | 0;
  if (t === 10) return u64();
  if (t === 11) return Number(readSync(fd, buf, 0, 8, pos) && buf.readBigInt64LE(0));
  if (t === 6) { readSync(fd, buf, 0, 4, pos); pos += 4; return buf.readFloatLE(0); }
  if (t === 7) { readSync(fd, buf, 0, 1, pos); pos += 1; return !!buf[0]; }
  if (t === 0) { readSync(fd, buf, 0, 1, pos); pos += 1; return buf[0]; }
  if (t === 9) { const et = u32(); const n = u64(); for (let i=0;i<n;i++) skip(et); return `<array ${n}>`; }
  skip(t); return null;
}

const magic = Buffer.alloc(4); readSync(fd, magic, 0, 4, 0); pos = 4;
const version = u32();
const nTensors = u64();
const nKv = u64();
const want = new Set([
  'general.architecture','general.name','general.size_label',
  'qwen35moe.expert_count','qwen35moe.expert_used_count','qwen35moe.embedding_length','qwen35moe.feed_forward_length',
  'qwen35moe.block_count','qwen35moe.attention.head_count','qwen35moe.context_length',
]);
const out = {};
for (let i = 0; i < nKv; i++) {
  const k = str();
  const t = u32();
  if (want.has(k)) out[k] = readVal(t); else skip(t);
}
closeSync(fd);
console.log(JSON.stringify({ version, nTensors, nKv, ...out }, null, 2));
