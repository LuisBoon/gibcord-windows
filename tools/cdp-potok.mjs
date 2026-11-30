// Chromium sterowany przez potok (--remote-debugging-pipe) zamiast portu debugowania — dla zrzutów ekranu i testów na serwerze.
// Dlaczego (przegląd kodu 29.11, pkt 33): z --remote-debugging-port każdy proces na serwerze mógł się podłączyć do przeglądarki
// działającej jako root, a po przerwanym skrypcie Chromium zostawał osierocony z otwartym portem.
// Tutaj:
//   - nie ma żadnego portu TCP; CDP idzie przez deskryptory 3 (do przeglądarki) i 4 (od przeglądarki), wiadomości rozdziela \0,
//   - gdy ten proces zniknie (nawet kill -9), potok się zamyka i Chromium sam się kończy,
//   - zamknij() oraz haki na exit / SIGINT / SIGTERM / SIGHUP zabijają całą grupę procesów przeglądarki i usuwają profil
//     — także po błędzie w skrypcie albo Ctrl+C.
// Użycie:
//   import { uruchomChromium } from '/root/gibcord6/cdp-potok.mjs';
//   const b = await uruchomChromium({ argumenty: ['--window-size=1440,1000'] });
//   try { const k = await b.karta(); await k.send('Page.navigate', { url }); const v = await k.ev('document.title'); }
//   finally { await b.zamknij(); }
// k.send(metoda, parametry) zwraca całą odpowiedź CDP ({ id, result } albo { id, error }) — jak dawniej przez WebSocket.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const otwarte = new Set();
let haki = false;
function zalozHaki() {
  if (haki) return;
  haki = true;
  process.on('exit', () => { for (const b of [...otwarte]) b.zabij(); });
  for (const sig of ['SIGINT', 'SIGTERM', 'SIGHUP']) process.on(sig, () => { for (const b of [...otwarte]) b.zabij(); process.exit(128 + (os.constants.signals[sig] || 0)); });
}
const czekaj = ms => new Promise(r => setTimeout(r, ms));

export async function uruchomChromium({ argumenty = [], nice = 10, owijka = [], przedrostek = 'gc-chromium-', polecenie = 'chromium', czasStartu = 20000 } = {}) {
  zalozHaki();
  const profil = fs.mkdtempSync(path.join('/tmp', przedrostek)); // zawsze /tmp: Chromium ma limit długości ścieżki gniazda SingletonSocket
  const cmd = [...owijka, 'nice', '-n', String(nice), polecenie, '--headless=new', '--no-sandbox', '--remote-debugging-pipe', `--user-data-dir=${profil}`,
    '--no-first-run', '--no-default-browser-check', ...argumenty, 'about:blank'];
  // detached: własna grupa procesów → zabij() trafia też w procesy potomne Chromium (renderer, gpu, zygote)
  const p = spawn(cmd[0], cmd.slice(1), { stdio: ['ignore', 'ignore', 'pipe', 'pipe', 'pipe'], detached: true, env: { ...process.env, TMPDIR: '/tmp' } });
  const wej = p.stdio[3], wyj = p.stdio[4];
  let nr = 0, koniecGrupy = false, ogon = '';
  const czeka = new Map(), sluchacze = new Set();
  const koniec = new Promise(r => p.once('exit', r));
  p.stderr.setEncoding('utf8'); p.stderr.on('data', d => { ogon = (ogon + d).slice(-3000); });
  p.once('exit', () => { for (const [id, ok] of czeka) ok({ id, error: { message: 'przeglądarka się zamknęła' } }); czeka.clear(); });
  p.once('error', () => {});
  wej.on('error', () => {}); wyj.on('error', () => {});

  let kawalki = [];
  wyj.setEncoding('utf8');
  wyj.on('data', d => {
    for (let i; (i = d.indexOf('\0')) >= 0; d = d.slice(i + 1)) {
      kawalki.push(d.slice(0, i));
      let m; try { m = JSON.parse(kawalki.join('')); } catch { m = null; }
      kawalki = [];
      if (!m) continue;
      if (m.id && czeka.has(m.id)) { czeka.get(m.id)(m); czeka.delete(m.id); } else for (const f of sluchacze) f(m);
    }
    if (d) kawalki.push(d);
  });

  const send = (method, params = {}, sessionId) => new Promise(ok => {
    if (p.exitCode !== null || p.signalCode !== null) return ok({ error: { message: 'przeglądarka nie działa' } });
    const id = ++nr;
    czeka.set(id, ok);
    wej.write(JSON.stringify(sessionId ? { id, method, params, sessionId } : { id, method, params }) + '\0');
  });

  const b = {
    pid: p.pid, profil, send,
    on: f => { sluchacze.add(f); return () => sluchacze.delete(f); },
    zabij() { // synchronicznie: cała grupa SIGKILL + profil (używane też w haku exit)
      otwarte.delete(b);
      if (!koniecGrupy) { koniecGrupy = true; try { process.kill(-p.pid, 'SIGKILL'); } catch {} }
      try { fs.rmSync(profil, { recursive: true, force: true }); } catch {}
    },
    async zamknij() {
      if (!otwarte.has(b)) return;
      await Promise.race([send('Browser.close'), czekaj(3000)]);
      await Promise.race([koniec, czekaj(3000)]);
      b.zabij(); // reszta grupy (gdyby coś zostało) i profil
    },
    async karta({ url = 'about:blank' } = {}) {
      const t = await send('Target.createTarget', { url });
      if (t.error) throw new Error('Target.createTarget: ' + t.error.message);
      const a = await send('Target.attachToTarget', { targetId: t.result.targetId, flatten: true });
      if (a.error) throw new Error('Target.attachToTarget: ' + a.error.message);
      const sid = a.result.sessionId, sl = new Set();
      sluchacze.add(m => { if (m.sessionId === sid) for (const f of sl) f(m); });
      const s = (method, params = {}) => send(method, params, sid);
      return {
        targetId: t.result.targetId, sessionId: sid, send: s,
        on: f => { sl.add(f); return () => sl.delete(f); },
        ev: async (wyrazenie, { rzucaj = true } = {}) => {
          const r = await s('Runtime.evaluate', { expression: wyrazenie, awaitPromise: true, returnByValue: true });
          if (rzucaj && (r.error || r.result?.exceptionDetails)) throw new Error(JSON.stringify(r.error || r.result.exceptionDetails).slice(0, 400));
          return r.result?.result?.value;
        },
        zamknij: () => send('Target.closeTarget', { targetId: t.result.targetId }),
      };
    },
  };
  otwarte.add(b);
  const v = await Promise.race([send('Browser.getVersion'), czekaj(czasStartu).then(() => null), koniec.then(() => null)]);
  if (!v || v.error) { b.zabij(); throw new Error('Chromium nie wystartował' + (ogon ? ': ' + ogon.trim().split('\n').slice(-3).join(' | ') : '')); }
  b.wersja = v.result.product;
  return b;
}
