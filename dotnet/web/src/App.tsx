// AIS AssetTrack console - shell: header, tabs, sign-in, Ctrl K search, theme. Developed by RYZ Systems
import { useCallback, useEffect, useState } from 'react';
import { api, setLogoutHandler, setToken, token, Json } from './api';
import Dashboard from './pages/Dashboard';
import Pallets from './pages/Pallets';
import Timeline from './pages/Timeline';
import Search from './Search';
import Gcs from './pages/Gcs';
import Tower from './pages/Tower';
import Users from './pages/Users';
import Blankets from './pages/Blankets';
import { SyncMonitor, Reports, Audit, Activity, Reminders } from './pages/Monitor';
import { Zones, Position, Misses, Live, Gate } from './pages/PlantViews';
import PickLists from './pages/PickLists';
import PdiStatus from './pages/PdiStatus';
import Stock from './pages/Stock';
import Slips from './pages/Slips';

export type Me = { user_id: string; name: string; plant: string | null; roles: string[]; perms: string[]; must_change_pw: boolean; picklist_source?: string };
export const can = (me: Me, ...p: string[]) => p.some(x => me.perms.includes(x));
export type Nav = (page: string, arg?: string) => void;
// [page, label, hint, permissions (any one opens the page; none = everyone), menu group]
export const TABS: [string, string, string, string[] | undefined, string][] = [
  ['dash', 'Dashboard', 'Pallet position, customer holding and live activity', undefined, 'Dashboard'],
  ['gcs', 'GCS inbox · PDI match', 'Open GCS with Bench trip, PDI result and loading', ['INTEGRATION_CONFIG', 'REPORTS_ALL', 'LOGISTICS_APPROVE', 'CHALLAN_REQUEST', 'PDI_CHECK', 'REPORTS_PLANT'], 'Dispatch'],
  ['picklists', 'Pick lists', 'Bench / GCS / empty-return pick lists, challan, approval, documents', undefined, 'Dispatch'],
  ['pdi', 'PDI status', 'QA results per LPN and the EBS transfers', undefined, 'Dispatch'],
  ['pallets', 'Pallets', 'Find any pallet - click one to see its timeline', undefined, 'Pallets'],
  ['timeline', 'Pallet timeline', 'Every movement of one pallet, newest first', undefined, 'Pallets'],
  ['zones', 'Zones (in plant)', 'Loaded / empty pallets per zone of a plant', undefined, 'Pallets'],
  ['position', 'Plant position', 'Where are our pallets - home, other plants, customers', undefined, 'Pallets'],
  ['misses', 'Missed scans', 'Skipped scan points and who should have scanned', undefined, 'Pallets'],
  ['stock', 'WMS stock & LPN', 'Stock age, upload, reservations, LPN search', undefined, 'Stock'],
  ['blankets', 'Blanket & sub-inv', 'Blanket orders (SO master) and sub-inventory rules', undefined, 'Stock'],
  ['slips', 'Return slips', 'Empty pallets back from customers', undefined, 'Returns'],
  ['gate', 'Gate inward register', 'Every vehicle bringing pallets in', undefined, 'Returns'],
  ['reminders', 'Customer reminders', 'Overdue-pallet emails to customers', undefined, 'Returns'],
  ['live', 'Live transactions', 'Every HHT scan within 10 seconds', ['REPORTS_PLANT', 'REPORTS_ALL'], 'Monitor'],
  ['tower', 'Plant control tower', 'Every plant on one screen', ['REPORTS_PLANT', 'REPORTS_ALL'], 'Monitor'],
  ['sync', 'Sync monitor', 'HHT devices, rejected events, EBS integration queue', ['AUDIT_LOG', 'REPORTS_ALL', 'PLANT_USERS_ADMIN'], 'Monitor'],
  ['reports', 'Reports', 'Excel exports, overdue, tags, daily exception report', ['REPORTS_PLANT', 'REPORTS_ALL'], 'Audit'],
  ['activity', 'Activity log', 'Every action - web, HHT, external, system', ['AUDIT_LOG', 'REPORTS_ALL', 'PLANT_USERS_ADMIN', 'REPORTS_PLANT'], 'Audit'],
  ['audit', 'Audit log', 'Changes with old and new values', ['AUDIT_LOG'], 'Audit'],
  ['users', 'Users', 'Users, roles, unlock', ['PLANT_USERS_ADMIN', 'USER_ADMIN', 'INTEGRATION_CONFIG'], 'Admin'],
];
export const canOpen = (me: Me, t: (typeof TABS)[number]) => !t[3] || t[3].some(p => me.perms.includes(p));
export const VERSION = '2.0.0-alpha.34';

function readHash(): [string, string | undefined] {
  const [p, a] = location.hash.replace(/^#\/?/, '').split('/');
  return [p || 'dash', a ? decodeURIComponent(a) : undefined];
}

export function toast(msg: string, err = false) { window.dispatchEvent(new CustomEvent('at-toast', { detail: { msg, err } })); }

export default function App() {
  const [me, setMe] = useState<Me | null>(null);
  const [authed, setAuthed] = useState(!!token());
  const [route, setRoute] = useState(readHash());
  const [health, setHealth] = useState<Json>(null);
  const [online, setOnline] = useState(true);
  const [theme, setTheme] = useState<string>(() => { try { return localStorage.getItem('at-theme') || 'light'; } catch { return 'light'; } });
  const [menu, setMenu] = useState(false);
  const [search, setSearch] = useState(false);
  const [t, setT] = useState<{ msg: string; err: boolean } | null>(null);

  useEffect(() => { document.documentElement.dataset.theme = theme; try { localStorage.setItem('at-theme', theme); } catch { /* ignore */ } }, [theme]);
  useEffect(() => { setLogoutHandler(() => { setMe(null); setAuthed(false); }); }, []);
  useEffect(() => { const f = () => setRoute(readHash()); addEventListener('hashchange', f); return () => removeEventListener('hashchange', f); }, []);
  useEffect(() => {
    const f = (e: Event) => { const d = (e as CustomEvent).detail; setT(d); setTimeout(() => setT(null), 4500); };
    addEventListener('at-toast', f); return () => removeEventListener('at-toast', f);
  }, []);
  useEffect(() => {
    const ping = () => api('/health').then(h => { setHealth(h); setOnline(true); }).catch(() => setOnline(false));
    ping(); const i = setInterval(ping, 30000); return () => clearInterval(i);
  }, []);
  useEffect(() => { if (authed) api<Me>('/auth/me').then(setMe).catch(() => {}); }, [authed]);
  useEffect(() => {
    const k = (e: KeyboardEvent) => { if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); if (authed) setSearch(true); } if (e.key === 'Escape') { setSearch(false); setMenu(false); } };
    addEventListener('keydown', k); return () => removeEventListener('keydown', k);
  }, [authed]);

  const nav: Nav = useCallback((p, a) => { location.hash = '#/' + p + (a ? '/' + encodeURIComponent(a) : ''); }, []);
  const logout = () => { setToken(null); setMe(null); setAuthed(false); setMenu(false); };

  const [page, arg] = route;
  return (
    <>
      <header className="top">
        <div className="logo"><img src="/brand/ais-logo.png" alt="AIS" /></div>
        <div className="brand">AssetTrack</div>
        {me && <div className="who" title="Signed-in user · plant · role">{me.plant ?? 'All plants'} · {me.name}</div>}
        {me && <div className="search" onClick={() => setSearch(true)} title="Find a pallet, tag, GCS, challan, pick list or user"><span>🔍 Search pallets, GCS, vehicles, users…</span><b className="kbd">Ctrl K</b></div>}
        <div className="sp" />
        <span className="chip" title={online ? 'Server reachable - pages refresh by themselves' : 'Server not reachable - retrying every 30 s'}><i className={'dot' + (online ? '' : ' off')} />{online ? 'Live' : 'Offline'}</span>
        <button className="chip" onClick={() => setTheme(theme === 'dark' ? 'light' : 'dark')} title="Light / dark screen">☀ / ☾</button>
        <span className="chip" title={`Server ${health?.version ?? ''} · integration ${health?.integration_mode ?? ''} · console ${VERSION}`}>v{(health?.version ?? VERSION).replace(/-alpha.*/, '')} · .NET {String(health?.engine ?? '').match(/\d+/)?.[0] ?? ''}</span>
        {me && <div style={{ position: 'relative' }}>
          <button className="chip" onClick={() => setMenu(!menu)}>{initials(me.name)} ▾</button>
          {menu && <div className="menu">
            <div className="mh">{me.name} ({me.user_id})<br />{me.roles.join(', ')}</div>
            <button onClick={() => { setMenu(false); location.href = '/'; }} title="Pages not yet moved to the new console">Open classic console</button>
            <button onClick={logout}>Sign out</button>
          </div>}
        </div>}
      </header>

      {!authed ? <Login onDone={() => setAuthed(true)} /> : me?.must_change_pw ? <ChangePw onDone={() => api<Me>('/auth/me').then(setMe)} /> : <>
        {me && <Menu me={me} page={page} nav={nav} />}
        <main>
          {!me ? <div className="empty">Loading…</div>
            : page === 'pallets' ? <Pallets key={arg ?? ''} me={me} nav={nav} status={arg} />
            : page === 'timeline' ? <Timeline palletNo={arg} nav={nav} />
            : page === 'gcs' ? <Gcs me={me} nav={nav} />
            : page === 'tower' ? <Tower me={me} nav={nav} />
            : page === 'picklists' ? <PickLists me={me} nav={nav} />
            : page === 'pdi' ? <PdiStatus me={me} nav={nav} picklist={arg} />
            : page === 'stock' ? <Stock me={me} />
            : page === 'slips' ? <Slips me={me} />
            : page === 'zones' ? <Zones me={me} />
            : page === 'position' ? <Position me={me} />
            : page === 'misses' ? <Misses me={me} />
            : page === 'live' ? <Live me={me} />
            : page === 'gate' ? <Gate />
            : page === 'blankets' ? <Blankets me={me} />
            : page === 'sync' ? <SyncMonitor me={me} />
            : page === 'reports' ? <Reports me={me} nav={nav} />
            : page === 'audit' ? <Audit />
            : page === 'activity' ? <Activity me={me} />
            : page === 'reminders' ? <Reminders me={me} />
            : page === 'users' && canOpen(me, TABS.find(t => t[0] === 'users')!) ? <Users me={me} />
            : <Dashboard me={me} nav={nav} />}
        </main>
      </>}
      <div className="foot">AIS AssetTrack · Asahi India Glass Ltd. · Developed by RYZ Systems · console {VERSION}</div>
      {search && <Search nav={nav} close={() => setSearch(false)} />}
      {t && <div className={'toast' + (t.err ? ' e' : '')}>{t.msg}</div>}
    </>
  );
}

const initials = (s: string) => s.split(/\s+/).map(w => w[0]).join('').slice(0, 2).toUpperCase();

function Login({ onDone }: { onDone: () => void }) {
  const [u, setU] = useState(''); const [p, setP] = useState(''); const [err, setErr] = useState(''); const [busy, setBusy] = useState(false);
  const go = async (e: React.FormEvent) => {
    e.preventDefault(); setBusy(true); setErr('');
    try { const r = await api<Json>('/auth/login', { method: 'POST', body: { user_id: u, password: p, device_id: 'WEB' } }); setToken(r.token); onDone(); }
    catch (x) { setErr((x as Error).message); } finally { setBusy(false); }
  };
  return <div className="card login">
    <img src="/static/wordmark.png" alt="AssetTrack" style={{ maxWidth: 260 }} />
    <h2 style={{ justifyContent: 'center' }}>Sign in</h2>
    <form onSubmit={go}>
      <label className="f">User ID<input value={u} onChange={e => setU(e.target.value)} autoFocus autoComplete="username" /></label>
      <label className="f">Password<input type="password" value={p} onChange={e => setP(e.target.value)} autoComplete="current-password" /></label>
      {err && <div className="err small">{err}</div>}
      <button className="btn" disabled={busy || !u || !p}>{busy ? 'Signing in…' : 'Sign in'}</button>
    </form>
    <div className="hint">Same user ID and password as the HHT. 5 wrong tries lock the user for 30 minutes.</div>
  </div>;
}

function ChangePw({ onDone }: { onDone: () => void }) {
  const [o, setO] = useState(''); const [a, setA] = useState(''); const [b, setB] = useState(''); const [err, setErr] = useState('');
  const go = async (e: React.FormEvent) => {
    e.preventDefault(); setErr('');
    if (a !== b) { setErr('The two new passwords are not the same'); return; }
    try { const r = await api<Json>('/auth/change-password', { method: 'POST', body: { old_password: o, new_password: a } }); setToken(r.token); toast('Password changed'); onDone(); }
    catch (x) { setErr((x as Error).message); }
  };
  return <div className="card login">
    <h2 style={{ justifyContent: 'center' }}>Set a new password</h2>
    <div className="sub">First sign-in or the password was reset. Set your own password to continue.</div>
    <form onSubmit={go}>
      <label className="f">Current password<input type="password" value={o} onChange={e => setO(e.target.value)} /></label>
      <label className="f">New password<input type="password" value={a} onChange={e => setA(e.target.value)} /></label>
      <label className="f">New password again<input type="password" value={b} onChange={e => setB(e.target.value)} /></label>
      <div className="hint" style={{ marginTop: 0 }}>At least 8 characters, with letters and digits.</div>
      {err && <div className="err small">{err}</div>}
      <button className="btn" disabled={!o || !a}>Save new password</button>
    </form>
  </div>;
}

/** Menu bar: one button per group; groups with several pages open a list. */
function Menu({ me, page, nav }: { me: Me; page: string; nav: Nav }) {
  const [open, setOpen] = useState<string | null>(null);
  useEffect(() => { const f = () => setOpen(null); addEventListener('click', f); return () => removeEventListener('click', f); }, []);
  const groups = new Map<string, (typeof TABS)[number][]>();
  TABS.filter(t => canOpen(me, t)).forEach(t => groups.set(t[4], [...(groups.get(t[4]) ?? []), t]));
  return <nav className="tabs">{[...groups].map(([g, items]) => {
    const cur = items.find(t => t[0] === page);
    if (items.length === 1) return <button key={g} className={'tab' + (cur ? ' on' : '')} title={items[0][2]} onClick={() => nav(items[0][0])}>{items[0][1]}</button>;
    return <div key={g} style={{ position: 'relative' }}>
      <button className={'tab' + (cur ? ' on' : '')} onClick={e => { e.stopPropagation(); setOpen(open === g ? null : g); }}>{cur ? `${g} · ${cur[1]}` : g} ▾</button>
      {open === g && <div className="menu" style={{ left: 0, right: 'auto', top: 42, zIndex: 30 }}>
        {items.map(([k, l, h]) => <button key={k} title={h} onClick={() => { nav(k); setOpen(null); }} style={k === page ? { fontWeight: 700 } : undefined}>{l}<div className="small muted" style={{ fontWeight: 400 }}>{h}</div></button>)}
      </div>}
    </div>;
  })}</nav>;
}
