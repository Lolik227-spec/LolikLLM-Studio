// List tensor names from a GGUF file (read-only). Used to confirm the expert tensor
// naming pattern that LOLIK_PREFER_REPACK matches on ("_exps").
import { openSync, readSync, closeSync } from 'node:fs';

const path = process.argv[2];
if (!path) throw new Error('usage: node scripts/gguf_names.mjs <model.gguf>');
const filter = process.argv[3] ? new RegExp(process.argv[3]) : null;

const fd = openSync(path, 'r');
let pos = 0;
const buf = Buffer.alloc(8);
const u32 = () => { readSync(fd, buf, 0, 4, pos); pos += 4; return buf.readUInt32LE(0); };
const u64 = () => { readSync(fd, buf, 0, 8, pos); pos += 8; return Number(buf.readBigUInt64LE(0)); };
const str = () => { const n = u64(); const b = Buffer.alloc(n); readSync(fd, b, 0, n, pos); pos += n; return b.toString('utf8'); };
function skip(t) {
  const sizes = {0:1,1:1,2:2,3:2,4:4,5:4,6:4,7:1,10:8,11:8,12:8};
  if (t in sizes) { pos += sizes[t]; return; }
  if (t === 8) { str(); return; }
  if (t === 9) { const et = u32(); const n = u64(); for (let i = 0; i < n; i++) skip(et); return; }
  throw new Error('unknown type ' + t);
}

const magic = Buffer.alloc(4); readSync(fd, magic, 0, 4, 0); pos = 4;
const version = u32();
const nTensors = u64();
const nKv = u64();
for (let i = 0; i < nKv; i++) { str(); skip(u32()); }

let exps = 0, other = 0, shown = 0;
const shapes = new Map();
for (let i = 0; i < nTensors; i++) {
  const name = str();
  const nDims = u32();
  const dims = [];
  for (let d = 0; d < nDims; d++) dims.push(u64());
  const type = u32();
  u64(); // offset
  if (name.includes('_exps')) {
    exps++;
    const key = dims.join('x') + ':' + type;
    shapes.set(key, (shapes.get(key) || 0) + 1);
  } else {
    other++;
  }
  if ((!filter || filter.test(name)) && shown < 400) { console.log(`${name} dims=${dims.join('x')} type=${type}`); shown++; }
}
closeSync(fd);
console.log(JSON.stringify({ version, nTensors, exps, other, expsShapes: [...shapes] }, null, 2));
