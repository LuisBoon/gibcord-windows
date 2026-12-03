// 6.9.1 (5C): ikony aplikacji z plików SVG strony (web/ikony/*.svg) → Assets/Ikony: <id>.ico (okno, pasek zadań, zasobnik), <id>-nowe.ico (zasobnik
// z czerwoną kropką) i <id>.png (wybór w ustawieniach). Rysuje chromium bez okna. Użycie: node ikony.mjs <katalog z .svg> <katalog Assets/Ikony>
import fs from 'node:fs'; import os from 'node:os'; import path from 'node:path'; import zlib from 'node:zlib'; import { execFileSync } from 'node:child_process';
const [, , src, out] = process.argv;
const ids = fs.readdirSync(src).filter(f => f.endsWith('.svg')).map(f => f.slice(0, -4)).sort();
const SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256];
const svgs = Object.fromEntries(ids.map(i => [i, fs.readFileSync(path.join(src, i + '.svg')).toString('base64')]));
const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ikony-'));
fs.writeFileSync(path.join(tmp, 'p.html'), `<!doctype html><pre id=o></pre><script>(async()=>{const S=${JSON.stringify(svgs)},r=[];
for(const [id,b] of Object.entries(S)){const im=new Image();im.src='data:image/svg+xml;base64,'+b;await im.decode();
 for(const w of ${JSON.stringify(SIZES)})for(const dot of [0,1]){if(dot&&w>64)continue;const c=document.createElement('canvas');c.width=c.height=w;const x=c.getContext('2d');x.imageSmoothingQuality='high';
  if(w<64){const k=document.createElement('canvas');k.width=k.height=w*4;k.getContext('2d').drawImage(im,0,0,w*4,w*4);x.drawImage(k,0,0,w,w)}else x.drawImage(im,0,0,w,w);
  if(dot){const cx=w*.72,cy=w*.71;x.globalCompositeOperation='destination-out';x.beginPath();x.arc(cx,cy,w*.31,0,7);x.fill();x.globalCompositeOperation='source-over';x.fillStyle='#f03c46';x.beginPath();x.arc(cx,cy,w*.25,0,7);x.fill()}
  const d=x.getImageData(0,0,w,w).data;let s='';for(let i=0;i<d.length;i+=8190)s+=String.fromCharCode(...d.subarray(i,i+8190));r.push([id,w,dot,btoa(s)].join(' '))}}
document.getElementById('o').textContent=r.join('\\n');document.title='gotowe'})()</script>`);
const dom = execFileSync('chromium', ['--headless', '--no-sandbox', '--disable-gpu', '--virtual-time-budget=20000', '--dump-dom', 'file://' + path.join(tmp, 'p.html')], { maxBuffer: 1 << 28, stdio: ['ignore', 'pipe', 'ignore'] }).toString();
fs.rmSync(tmp, { recursive: true });
const px = {};
for (const l of dom.match(/<pre id="o">([^]*?)<\/pre>/)[1].trim().split('\n')) { const [id, w, dot, b] = l.split(' '); px[`${id} ${w} ${dot}`] = Buffer.from(b, 'base64'); }
fs.mkdirSync(out, { recursive: true });

const T = [...Array(256)].map((_, n) => { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; return c >>> 0; });
const crc = b => { let c = ~0 >>> 0; for (const x of b) c = T[(c ^ x) & 255] ^ (c >>> 8); return ~c >>> 0; };
function png(w, d) {
  const raw = Buffer.alloc((w * 4 + 1) * w); for (let y = 0; y < w; y++) d.copy(raw, y * (w * 4 + 1) + 1, y * w * 4, (y + 1) * w * 4);
  const ch = (t, b) => { const l = Buffer.alloc(4), e = Buffer.alloc(4), x = Buffer.concat([Buffer.from(t), b]); l.writeUInt32BE(b.length); e.writeUInt32BE(crc(x)); return Buffer.concat([l, x, e]); };
  const h = Buffer.alloc(13); h.writeUInt32BE(w, 0); h.writeUInt32BE(w, 4); h[8] = 8; h[9] = 6;
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), ch('IHDR', h), ch('IDAT', zlib.deflateSync(raw, { level: 9 })), ch('IEND', Buffer.alloc(0))]);
}
// małe rozmiary jak w dotychczasowych ikonach: nieskompresowane 32 bity (wiersze od dołu, BGRA) + pusta maska; 128 i 256 jako PNG
function bmp(w, d) {
  const mask = Math.ceil(w / 32) * 4 * w, b = Buffer.alloc(40 + w * w * 4 + mask);
  b.writeUInt32LE(40, 0); b.writeInt32LE(w, 4); b.writeInt32LE(w * 2, 8); b.writeUInt16LE(1, 12); b.writeUInt16LE(32, 14); b.writeUInt32LE(w * w * 4 + mask, 20);
  for (let y = 0; y < w; y++) for (let x = 0; x < w; x++) { const s = (y * w + x) * 4, t = 40 + ((w - 1 - y) * w + x) * 4; b[t] = d[s + 2]; b[t + 1] = d[s + 1]; b[t + 2] = d[s]; b[t + 3] = d[s + 3]; }
  return b;
}
function ico(list) {
  const h = Buffer.alloc(6 + 16 * list.length); h.writeUInt16LE(1, 2); h.writeUInt16LE(list.length, 4); let at = h.length;
  const parts = list.map(([w, d], i) => { const b = w >= 128 ? png(w, d) : bmp(w, d), o = 6 + i * 16; h[o] = h[o + 1] = w === 256 ? 0 : w; h.writeUInt16LE(1, o + 4); h.writeUInt16LE(32, o + 6); h.writeUInt32LE(b.length, o + 8); h.writeUInt32LE(at, o + 12); at += b.length; return b; });
  return Buffer.concat([h, ...parts]);
}
for (const id of ids) {
  fs.writeFileSync(path.join(out, id + '.ico'), ico(SIZES.map(w => [w, px[`${id} ${w} 0`]])));
  fs.writeFileSync(path.join(out, id + '-nowe.ico'), ico(SIZES.filter(w => w <= 64).map(w => [w, px[`${id} ${w} 1`]])));
  fs.writeFileSync(path.join(out, id + '.png'), png(128, px[`${id} 128 0`]));
  console.log(id, 'OK');
}
