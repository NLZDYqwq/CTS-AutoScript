
const { spawn } = require('child_process');
const fs = require('fs');
const path = require('path');
const os = require('os');
const edge = 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
const html = 'file:///E:/dsh%E6%96%87%E4%BB%B6/CTS-Studio/CtsStudio/www/index.html';
const prof = path.join(os.tmpdir(), 'edgecdp' + Date.now());
const W = Number(process.env.W || 1266), H = Number(process.env.H || 813);
const child = spawn(edge, ['--headless=new', '--remote-debugging-port=9333', '--user-data-dir=' + prof,
  '--window-size=' + W + ',' + H, '--no-first-run', '--no-default-browser-check', html], { stdio: 'ignore' });
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function target() {
  for (let i = 0; i < 40; i++) {
    try {
      const list = await (await fetch('http://127.0.0.1:9333/json/list')).json();
      const p = list.find(t => t.type === 'page' && t.webSocketDebuggerUrl);
      if (p) return p;
    } catch (e) {}
    await sleep(300);
  }
  throw new Error('no target');
}
const expr = `
(() => {
  document.querySelectorAll('.view').forEach(v => v.classList.toggle('is-active', v.dataset.view === 'auto'));
  const pick = [['#autoOfflineSeg','seg'],['#dryRunToggle','sw'],['#autoRewardMasterToggle','sw'],['#autoBuyMasterToggle','sw'],['#autoUpgradeToggle','sw'],['#autoGardenToggle','sw'],['#gardenAmountSeg','seg'],['#gardenInterval','input']];
  const rows = pick.map(([s,tag]) => {
    const el = document.querySelector(s);
    const r = el.getBoundingClientRect();
    const row = el.closest('.auto-row') || el.closest('.card-head');
    const rr = row.getBoundingClientRect();
    return { sel: s, tag, right: +r.right.toFixed(1), h: +r.height.toFixed(1),
             cy: +(r.top + r.height/2).toFixed(1), rowCy: +(rr.top + rr.height/2).toFixed(1),
             delta: +((r.top + r.height/2) - (rr.top + rr.height/2)).toFixed(1), rowH: +rr.height.toFixed(1) };
  });
  const cards = [...document.querySelectorAll('.view[data-view="auto"] .card')].map(c => { const r = c.getBoundingClientRect(); return { left: +r.left.toFixed(1), right: +r.right.toFixed(1) }; });
  return JSON.stringify({ rows, cards, vw: innerWidth + 'x' + innerHeight });
})()
`;
(async () => {
  const t = await target();
  const ws = new WebSocket(t.webSocketDebuggerUrl);
  let id = 0; const pending = new Map();
  ws.addEventListener('message', ev => { const m = JSON.parse(ev.data); if (m.id && pending.has(m.id)) { pending.get(m.id)(m); pending.delete(m.id); } });
  const send = (method, params) => new Promise(res => { const i = ++id; pending.set(i, res); ws.send(JSON.stringify({ id: i, method, params: params || {} })); });
  await new Promise(r => ws.addEventListener('open', r));
  await send('Runtime.enable');
  await sleep(1200);
  const r = await send('Runtime.evaluate', { expression: expr, returnByValue: true });
  console.log(r.result.result.value || JSON.stringify(r).slice(0, 500));
  ws.close(); child.kill(); process.exit(0);
})().catch(e => { console.log('ERR', e.message); child.kill(); process.exit(1); });
