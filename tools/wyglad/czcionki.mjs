// 6.9.1: czcionki nicków — rozpakowanie .woff ze strony do .ttf (Windows nie czyta .woff z pliku aplikacji). WOFF 1.0 to ten sam plik spakowany
// zlibem, więc nic się w czcionce nie zmienia. Użycie: node czcionki.mjs <katalog z .woff i *-OFL.txt> <katalog Assets/Fonts>
import fs from 'node:fs'; import path from 'node:path'; import zlib from 'node:zlib';
const [, , src, out] = process.argv;
const PL = 'ąćęłńóśźżĄĆĘŁŃÓŚŹŻ';
for (const name of ['Fredoka', 'Nunito', 'PatrickHand', 'PixelifySans']) {
  const w = fs.readFileSync(path.join(src, name + '.woff'));
  if (w.toString('latin1', 0, 4) !== 'wOFF') throw new Error(name + ': to nie WOFF 1.0');
  const n = w.readUInt16BE(12), tabs = [];
  for (let i = 0; i < n; i++) {
    const o = 44 + i * 20, off = w.readUInt32BE(o + 4), comp = w.readUInt32BE(o + 8), orig = w.readUInt32BE(o + 12);
    const raw = w.subarray(off, off + comp), data = comp < orig ? zlib.inflateSync(raw) : Buffer.from(raw);
    if (data.length !== orig) throw new Error(name + ': zła długość tabeli');
    tabs.push({ tag: w.toString('latin1', o, o + 4), sum: w.readUInt32BE(o + 16), data });
  }
  const p2 = 2 ** Math.floor(Math.log2(n)), head = Buffer.alloc(12 + 16 * n);
  head.writeUInt32BE(w.readUInt32BE(4), 0); head.writeUInt16BE(n, 4); head.writeUInt16BE(p2 * 16, 6); head.writeUInt16BE(Math.log2(p2), 8); head.writeUInt16BE(n * 16 - p2 * 16, 10);
  let at = head.length; const parts = [head];
  tabs.sort((a, b) => (a.tag < b.tag ? -1 : 1)).forEach((t, i) => {
    const o = 12 + i * 16; head.write(t.tag, o, 'latin1'); head.writeUInt32BE(t.sum, o + 4); head.writeUInt32BE(at, o + 8); head.writeUInt32BE(t.data.length, o + 12);
    const pad = (4 - (t.data.length % 4)) % 4; parts.push(t.data, Buffer.alloc(pad)); at += t.data.length + pad;
  });
  const ttf = Buffer.concat(parts);
  fs.writeFileSync(path.join(out, name + '.ttf'), ttf);
  fs.copyFileSync(path.join(src, name + '-OFL.txt'), path.join(out, name + '-OFL.txt'));
  info(name, ttf, tabs);
}
info('Sora (już w aplikacji)', null, tables(fs.readFileSync(path.join(out, 'Sora.ttf'))));

function tables(b) { const n = b.readUInt16BE(4), r = []; for (let i = 0; i < n; i++) { const o = 12 + i * 16; r.push({ tag: b.toString('latin1', o, o + 4), data: b.subarray(b.readUInt32BE(o + 8), b.readUInt32BE(o + 8) + b.readUInt32BE(o + 12)) }); } return r; }
function info(label, ttf, tabs) {
  const get = t => tabs.find(x => x.tag === t)?.data, nm = get('name'), names = {};
  for (let i = 0; i < nm.readUInt16BE(2); i++) { const o = 6 + i * 12; if (nm.readUInt16BE(o) !== 3 || nm.readUInt16BE(o + 4) !== 0x409) continue; const id = nm.readUInt16BE(o + 6), s = nm.readUInt16BE(4) + nm.readUInt16BE(o + 10); if ([1, 2, 16, 17].includes(id)) names[id] = Buffer.from(nm.subarray(s, s + nm.readUInt16BE(o + 8))).swap16().toString('utf16le'); }
  const cm = get('cmap'), has = new Set();
  for (let i = 0; i < cm.readUInt16BE(2); i++) {
    const s = cm.readUInt32BE(4 + i * 8 + 4), f = cm.readUInt16BE(s);
    if (f === 4) { const c = cm.readUInt16BE(s + 6) / 2; for (let k = 0; k < c; k++) { const e = cm.readUInt16BE(s + 14 + k * 2), b = cm.readUInt16BE(s + 16 + c * 2 + k * 2); for (let x = b; x <= e && x < 0xffff; x++) has.add(x); } }
    if (f === 12) for (let k = 0; k < cm.readUInt32BE(s + 12); k++) for (let x = cm.readUInt32BE(s + 16 + k * 12); x <= cm.readUInt32BE(s + 20 + k * 12); x++) has.add(x);
  }
  const fv = get('fvar'), axes = []; if (fv) for (let i = 0; i < fv.readUInt16BE(8); i++) { const o = fv.readUInt16BE(4) + i * fv.readUInt16BE(10); axes.push(`${fv.toString('latin1', o, o + 4)} ${fv.readInt32BE(o + 4) / 65536}–${fv.readInt32BE(o + 12) / 65536} (domyślnie ${fv.readInt32BE(o + 8) / 65536})`); }
  console.log(label, ttf ? ttf.length + ' B' : '', JSON.stringify(names), 'osie:', axes.join(', ') || 'brak', 'OS/2 waga', get('OS/2').readUInt16BE(4), 'brak polskich liter:', [...PL].filter(c => !has.has(c.codePointAt(0))).join('') || 'żadnej');
}
