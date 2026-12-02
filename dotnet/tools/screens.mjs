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
await pg.goto(base + '/classic'); await pg.waitForTimeout(1500);
await pg.screenshot({ path: `${out}/web_01_login.png` });
await pg.evaluate(tok => localStorage.setItem('tok', tok), t);
await pg.goto(base + '/classic'); await pg.waitForTimeout(1500);
let n = 2;
for (const [key, name] of [['dash', 'dashboard'], ['pallets', 'pallets'], ['picklists', 'pick_lists'], ['stock', 'wms_stock'], ['slips', 'return_slips'], ['masters', 'masters'], ['users', 'users'], ['reports', 'reports'], ['activity', 'activity'], ['sync', 'sync_monitor']]) {
  await pg.evaluate(k => { PAGE = k; render(); }, key).catch(e => console.log('NAV', key, e.message));   // same as clicking the menu item
  await pg.waitForTimeout(1500);
  await pg.screenshot({ path: `${out}/web_${String(n++).padStart(2, '0')}_${name}.png` });
}
// new React console (Phase 4)
await pg.goto(base + '/app/#/pallets'); await pg.waitForTimeout(1500); await pg.locator('nav.tabs button', { hasText: 'Pallets' }).first().click(); await pg.waitForTimeout(500);
await pg.screenshot({ path: `${out}/new_menu.png` });
await pg.goto(base + '/app/#/slips'); await pg.waitForTimeout(2000); await pg.locator('tr.click').first().click().catch(() => {}); await pg.waitForTimeout(1000);
await pg.screenshot({ path: `${out}/new_slip_lines.png` });
await pg.goto(base + '/app/#/gcs'); await pg.waitForTimeout(2500); await pg.locator('tr.click').first().click().catch(() => {}); await pg.waitForTimeout(800);
await pg.screenshot({ path: `${out}/new_gcs_cards.png` });
for (const [key, name] of [['dash', 'dashboard'], ['gcs', 'gcs_pdi_match'], ['pallets', 'pallets'], ['timeline/SCREEN-DEMO-1', 'timeline'], ['picklists', 'pick_lists'], ['pdi/PL-AAC-30017', 'pdi_status'], ['stock', 'wms_stock'], ['slips', 'return_slips'], ['zones', 'zones'], ['position', 'plant_position'], ['misses', 'missed_scans'], ['live', 'live'], ['gate', 'gate_register'], ['blankets', 'blankets'], ['tower', 'plant_control_tower'], ['sync', 'sync_monitor'], ['reports', 'reports'], ['activity', 'activity'], ['audit', 'audit'], ['reminders', 'reminders'], ['users', 'users'], ['masters', 'masters'], ['bench', 'bench_link'], ['gcsset', 'gcs_settings']]) {
  await pg.goto(base + '/app/#/' + key); await pg.waitForTimeout(2000);
  await pg.screenshot({ path: `${out}/new_${name}.png` });
}
await pg.goto(base + '/app/#/dash'); await pg.waitForTimeout(1500); await pg.keyboard.press('Control+k'); await pg.keyboard.type('SCREEN'); await pg.waitForTimeout(1200);
await pg.screenshot({ path: `${out}/new_ctrl_k.png` });
await pg.keyboard.press('Escape'); await pg.locator('button.chip', { hasText: '☾' }).click(); await pg.waitForTimeout(1200);
await pg.screenshot({ path: `${out}/new_dashboard_dark.png` });
await b.close();
