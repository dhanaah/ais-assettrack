// Screenshots of the web console served by the .NET server (CI review). Developed by RYZ Systems
import { chromium } from 'playwright';
const base = process.env.BASE || 'http://localhost:5099', out = process.env.OUT || 'screens';
const j = (r) => r.json();
const post = (p, b, t) => fetch(base + p, { method: 'POST', headers: { 'content-type': 'application/json', ...(t ? { authorization: 'Bearer ' + t } : {}) }, body: JSON.stringify(b) }).then(j);
const L = await post('/api/v1/auth/login', { user_id: 'admin', password: 'Admin@123', device_id: 'WEB' }); console.log('LOGIN', JSON.stringify(L).slice(0, 300));
const C = await post('/api/v1/auth/change-password', { old_password: 'Admin@123', new_password: 'Admin@2026x' }, L.token); console.log('CHPW', JSON.stringify(C).slice(0, 300));
let t = C.token || L.token;
for (const h of [{}, { 'x-device-id': 'WEB-Chrome-test' }]) { const r = await fetch(base + '/api/v1/auth/me', { headers: { authorization: 'Bearer ' + t, ...h } }); console.log('ME', JSON.stringify(h), r.status, (await r.text()).slice(0, 200)); }
const b = await chromium.launch();
const pg = await b.newPage({ viewport: { width: 1440, height: 900 }, deviceScaleFactor: 1 });
pg.on('pageerror', e => console.log('PAGE ERROR', e.message));
pg.on('response', r => { if (r.status() >= 400) r.text().then(x => console.log('HTTP', r.status(), r.request().method(), r.url(), JSON.stringify(r.request().headers()), x.slice(0, 200))).catch(() => {}); });
pg.on('console', m => { if (m.type() === 'error') console.log('CONSOLE', m.text()); });
await pg.goto(base + '/'); await pg.waitForTimeout(1500);
await pg.screenshot({ path: `${out}/web_01_login.png` });
await pg.evaluate(tok => localStorage.setItem('tok', tok), t);
for (const [i, name] of [['02', 'Dashboard'], ['03', 'Pallets'], ['04', 'Pick Lists'], ['05', 'Masters'], ['06', 'Reports']]) {
  await pg.goto(base + '/'); await pg.waitForTimeout(1200);
  if (name !== 'Dashboard') {
    const btn = pg.locator('#nav button', { hasText: name }).first();
    if (await btn.count()) { await btn.click(); await pg.waitForTimeout(300); const item = pg.locator('#nav .dd.open button, #nav .dd.open a', { hasText: name }).first(); if (await item.count()) await item.click(); }
    else { const any = pg.locator(`#nav :text("${name}")`).first(); if (await any.count()) await any.click(); }
    await pg.waitForTimeout(1500);
  }
  await pg.screenshot({ path: `${out}/web_${i}_${name.toLowerCase().replace(/ /g, '_')}.png`, fullPage: false });
}
await b.close();
