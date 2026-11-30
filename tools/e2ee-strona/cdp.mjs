// Minimalny klient CDP: uruchamia chromium (osobny profil), otwiera stronę, eval, zrzut ekranu.
// Przeglądarka przez potok (../cdp-potok.mjs) — bez portu debugowania; zamyka się też po błędzie, Ctrl+C i końcu procesu (przegląd 29.11, pkt 33).
import fs from 'node:fs';
import { uruchomChromium } from '../cdp-potok.mjs';
export async function browser(name, _port, w = 1280, h = 800) { // _port: dawniej port debugowania — zostaje dla zgodności wywołań
  // chromium w osobnej grupie z limitem pamięci (maszyna ma mało RAM i działa na niej produkcja)
  const pb = await uruchomChromium({ nice: 0, przedrostek: `gc-e2ee-${name}-`, owijka: ['systemd-run', '--scope', '-q', '-p', `MemoryMax=${process.env.CHROME_MEM || '650M'}`, '-p', 'MemorySwapMax=0'],
    argumenty: ['--js-flags=--max-old-space-size=256', '--disable-gpu', `--window-size=${w},${h}`, '--use-fake-ui-for-media-stream', '--use-fake-device-for-media-stream', '--autoplay-policy=no-user-gesture-required', '--hide-scrollbars'] });
  const k = await pb.karta(), logs = [];
  k.on(m => { if (m.method === 'Runtime.consoleAPICalled') logs.push(m.params.type + ': ' + m.params.args.map(a => a.value ?? a.description).join(' ')); else if (m.method === 'Runtime.exceptionThrown') logs.push('EXC: ' + (m.params.exceptionDetails.exception?.description || m.params.exceptionDetails.text)); });
  const send = k.send;
  await send('Runtime.enable'); await send('Page.enable');
  await send('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: process.env.DPR ? +process.env.DPR : 1, mobile: !!process.env.MOBILE }); if (process.env.MOBILE) await send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 5 });
  const b = {
    logs, send,
    go: async url => { await send('Page.navigate', { url }); await new Promise(r => setTimeout(r, 2500)); },
    ev: async (expr) => { const r = await send('Runtime.evaluate', { expression: expr, awaitPromise: true, returnByValue: true }); if (r.result?.exceptionDetails) throw new Error(name + ': ' + (r.result.exceptionDetails.exception?.description || r.result.exceptionDetails.text)); return r.result?.result?.value; },
    shot: async file => { const r = await send('Page.captureScreenshot', { format: 'png' }); fs.writeFileSync(file, Buffer.from(r.result.data, 'base64')); },
    click: async (x, y) => { for (const type of ['mousePressed', 'mouseReleased']) await send('Input.dispatchMouseEvent', { type, x, y, button: 'left', clickCount: 1 }); },
    close: () => pb.zabij(), // cała grupa procesów przeglądarki + profil
  };
  return b;
}
export const wait = ms => new Promise(r => setTimeout(r, ms));
