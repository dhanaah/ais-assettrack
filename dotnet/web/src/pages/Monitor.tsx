// Monitor & audit: sync monitor (devices, rejected events, integration), reports, audit log, activity log, customer reminders. Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json, fmt, openT } from '../api';
import { can, toast, type Me, type Nav } from '../App';
import { statusBadge } from './Pallets';
import { Table, Btn } from '../ui';

const ver = (v: string) => String(v).split(/[.-]/).slice(0, 3).map(n => +n || 0);
const older = (a: string, b: string) => { const A = ver(a), B = ver(b); for (let i = 0; i < 3; i++) { if (A[i] !== B[i]) return A[i] < B[i]; } return false; };
const ago = (d?: string | null) => d ? Date.now() - new Date(String(d) + (String(d).endsWith('Z') ? '' : 'Z')).getTime() : Infinity;
const open = (u: string) => openT(u).catch(e => toast(e.message, true));

export function SyncMonitor({ me }: { me: Me }) {
  const [r, setR] = useState<Json>(null); const [ig, setIg] = useState<Json>(null); const [h, setH] = useState<Json>({});
  const load = () => { api('/sync/monitor').then(setR).catch(e => toast(e.message, true)); api('/reports/integration').then(setIg).catch(() => {}); api('/health').then(setH).catch(() => {}); };
  useEffect(() => { load(); const i = setInterval(load, 30000); return () => clearInterval(i); }, []);
  const block = (d: Json) => { if (d.blocked || confirm(`Block ${d.device_id}? It cannot sync until unblocked.`)) api(`/sync/devices/${encodeURIComponent(d.device_id)}/block?blocked=${!d.blocked}`, { method: 'POST' }).then(load).catch(e => toast(e.message, true)); };
  if (!r) return <div className="empty">Loading…</div>;
  const online = r.devices.filter((d: Json) => !d.blocked && ago(d.last_seen) < 15 * 60e3).length;
  return <>
    <div className="kpis">
      <div className="kpi" style={{ ['--c' as string]: 'var(--green)' }}><div className="l">Devices online</div><div className="v">{online}</div><div className="d">of {r.devices.length} · seen in the last 15 min</div></div>
      <div className="kpi" style={{ ['--c' as string]: r.exceptions.length ? 'var(--red)' : 'var(--green)' }}><div className="l">Rejected events</div><div className="v">{r.exceptions.length}</div></div>
      <div className="kpi" style={{ ['--c' as string]: 'var(--amber)' }}><div className="l">Integration queue</div><div className="v">{ig?.retry_queue?.length ?? '…'}</div><div className="d">mode {ig?.mode}</div></div>
      <div className="kpi"><div className="l">HHT app minimum</div><div className="v" style={{ fontSize: 22 }}>{h.min_client ?? '-'}</div></div>
    </div>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Devices</h2><div className="sub">Refreshes every 30 s · offline = not seen for 15 minutes</div>
      <Table rows={r.devices} empty="No device has synced yet" cols={[['Device', x => <b>{x.device_id}</b>], ['Plant', 'plant'], ['Last seen', 'last_seen'], ['Last user', 'last_user'],
        ['App', x => <>{x.app_version} {h.min_client && x.app_version && older(x.app_version, h.min_client) && <span className="b red" title={'Older than ' + h.min_client + ' - install the latest APK'}>UPDATE</span>}</>],
        ['Pending', 'pending', 'Events waiting on the device (as reported)'],
        ['Status', x => x.blocked ? statusBadge('BLOCKED') : ago(x.last_seen) > 15 * 60e3 ? <span className="b amber">OFFLINE</span> : <span className="b green">ONLINE</span>]]}
        actions={d => can(me, 'PLANT_USERS_ADMIN') ? <Btn danger={!d.blocked} onClick={() => block(d)}>{d.blocked ? 'Unblock' : 'Block'}</Btn> : null} />
    </div>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Rejected / exception events</h2>
      <Table rows={r.exceptions} empty="No rejected events 👍" cols={[['Time', 'ts'], ['Device', 'device'], ['User', 'user'], ['Plant', 'plant'], ['Type', 'type'], ['Status', x => statusBadge(x.status)], ['Result', x => <span className="wrap" style={{ display: 'inline-block', maxWidth: 320 }}>{x.result}</span>], ['Payload', x => <span className="muted small" title={x.payload}>{String(x.payload ?? '').slice(0, 60)}</span>]]} />
    </div>
    {ig && <div className="card">
      <h2>Integration (mode: {ig.mode})<span style={{ flex: 1 }} />{can(me, 'INTEGRATION_CONFIG') && <Btn onClick={() => api<Json>('/reports/integration/retry', { method: 'POST' }).then(x => { toast(`Retried: ${x.done} done, ${x.failed} failed`, x.failed > 0); load(); }).catch(e => toast(e.message, true))}>Retry pending now</Btn>}</h2>
      <div className="sub">STUB = test answers, OFF = nothing sent, LIVE = Oracle EBS · the queue is retried every 5 minutes</div>
      <h3 className="small muted" style={{ margin: '8px 0 6px' }}>RETRY QUEUE</h3>
      <Table rows={ig.retry_queue} empty="Queue empty" cols={[['Kind', 'kind'], ['Ref', 'ref'], ['Created', x => fmt(x.created)], ['Attempts', 'attempts'], ['Status', x => statusBadge(x.status)], ['Last error', x => <span className="wrap" style={{ display: 'inline-block', maxWidth: 380 }}>{x.last_error}</span>]]} />
      <h3 className="small muted" style={{ margin: '14px 0 6px' }}>RECENT CALLS</h3>
      <Table rows={ig.log} empty="No calls yet" cols={[['Time', 'ts'], ['System', 'system'], ['Op', 'op'], ['Ref', 'ref'], ['OK', x => x.ok ? '✅' : '❌'], ['Message', x => <span className="wrap" style={{ display: 'inline-block', maxWidth: 420 }}>{x.message}</span>]]} />
    </div>}
  </>;
}

const EXPORTS: [string, string][] = [['pallets', 'Pallets'], ['customer-holding', 'Holding'], ['overdue', 'Overdue'], ['plant-position', 'Position'], ['missed-scans', 'Missed scans'], ['picklists', 'Pick lists'], ['return-slips', 'Return slips'], ['lpn-stock', 'LPN stock'], ['movements', 'Movements 90 d']];
export function Reports({ me, nav }: { me: Me; nav: Nav }) {
  const [ov, setOv] = useState<Json[] | null>(null); const [ts, setTs] = useState<Json>({}); const [th, setTh] = useState<Json[]>([]);
  const [plants, setPlants] = useState<Json[]>([]); const [dp, setDp] = useState(me.plant ?? ''); const [pno, setPno] = useState('');
  useEffect(() => {
    api<Json[]>('/reports/overdue').then(setOv).catch(e => toast(e.message, true)); api('/reports/tag-stock').then(setTs).catch(() => {}); api<Json[]>('/reports/tag-history').then(setTh).catch(() => {});
    if (!me.plant) api<Json[]>('/plants').then(p => { setPlants(p); setDp(d => d || p[0]?.code || ''); }).catch(() => {});
  }, [me.plant]);
  const pq = me.plant ? '?plant=' + me.plant : '';
  return <>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Reports</h2><div className="sub">Excel downloads use your plant (central users: all plants) · the daily exception report opens ready to print</div>
      <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap', marginBottom: 12 }}>{EXPORTS.map(([k, l]) => <Btn key={k} onClick={() => open(`/api/v1/reports/export/${k}.xlsx${pq}`)}>⬇ {l}</Btn>)}</div>
      <div className="row">
        {!me.plant && <label className="f">Plant<select value={dp} onChange={e => setDp(e.target.value)}>{plants.map(p => <option key={p.code}>{p.code}</option>)}</select></label>}
        <button className="btn" onClick={() => open(`/api/v1/reports/daily-exceptions?plant=${dp}`)} disabled={!dp} title="Yesterday's missed scans, rejected events, open slips with exceptions, stuck pick lists">🖨 Daily exception report</button>
        <span style={{ flex: 1 }} />
        <form className="row" onSubmit={e => { e.preventDefault(); if (pno.trim()) nav('timeline', pno.trim()); }}>
          <label className="f">Pallet transaction history<input value={pno} onChange={e => setPno(e.target.value)} placeholder="Pallet / tag" /></label><button className="btn ghost">Open</button>
        </form>
      </div>
    </div>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Overdue pallets at customers {ov && <span className="b red">{ov.length}</span>}</h2>
      {!ov ? <div className="empty">Loading…</div> : <Table rows={ov} empty="None overdue 👍" onRow={x => nav('timeline', x.pallet_no)} cols={[['Pallet', x => <b>{x.pallet_no}</b>], ['Plant', 'plant'], ['Customer', 'customer'], ['Name', 'customer_name'], ['Days', x => <b className="err">{x.days}</b>], ['Limit', 'limit'], ['Challan', 'challan'], ['Chargeable', x => x.chargeable ? 'Y' : 'N']]} />}
    </div>
    <div className="grid g2e">
      <div className="card"><h2>Tag stock</h2><div style={{ marginTop: 8 }}><Table rows={Object.entries(ts).map(([k, v]) => ({ plant: k, ...(v as object) }))} empty="No tags" cols={[['Plant', 'plant'], ['In stock', 'IN_STOCK'], ['Assigned', 'ASSIGNED'], ['Retired', 'RETIRED']]} /></div></div>
      <div className="card"><h2>Tag change history</h2><div style={{ marginTop: 8 }}><Table rows={th} empty="No tag changes" cols={[['Time', 'ts'], ['Plant', 'plant'], ['Pallet', 'pallet_no'], ['Old tag', 'old_tag'], ['New tag', 'new_tag'], ['Reason', 'reason'], ['User', 'user']]} /></div></div>
    </div>
  </>;
}

export function Audit() {
  const [rows, setRows] = useState<Json[] | null>(null); const [q, setQ] = useState('');
  useEffect(() => { api<Json[]>('/reports/audit').then(setRows).catch(e => toast(e.message, true)); }, []);
  const list = (rows ?? []).filter(r => !q || JSON.stringify(r).toLowerCase().includes(q.toLowerCase()));
  return <div className="card">
    <h2>Audit log</h2><div className="sub">Every change to masters, users, settings and documents, with old and new values</div>
    <div className="row" style={{ marginBottom: 12 }}><label className="f">Find<input value={q} onChange={e => setQ(e.target.value)} placeholder="User, action, entity, value" style={{ minWidth: 280 }} /></label><span className="muted small" style={{ paddingBottom: 8 }}>{list.length} shown</span></div>
    {!rows ? <div className="empty">Loading…</div> : <Table rows={list} cols={[['Time', 'ts'], ['User', 'user_id'], ['Plant', 'plant_code'], ['Action', x => <b>{x.action}</b>], ['Entity', 'entity'], ['ID', 'entity_id'],
      ['Old', x => <span className="muted small" title={x.old_value ?? ''}>{(x.old_value || '').slice(0, 90)}</span>], ['New', x => <span className="small" title={x.new_value ?? ''}>{(x.new_value || '').slice(0, 110)}</span>], ['IP', 'ip']]} />}
  </div>;
}

const F0 = { user: '', plant: '', device: '', action: '', source: '', status: '', ref: '', q: '', frm: '', to: '' };
export function Activity({ me }: { me: Me }) {
  const [acts, setActs] = useState<string[]>([]); const [sum, setSum] = useState<Json>(null); const [r, setR] = useState<Json>(null);
  const [f, setF] = useState({ ...F0, plant: me.plant ?? '' });
  const qs = () => new URLSearchParams(Object.fromEntries(Object.entries(f).filter(([, v]) => v)));
  const search = () => api('/activity?' + qs()).then(setR).catch(e => toast(e.message, true));
  useEffect(() => { api<string[]>('/activity/actions').then(setActs).catch(() => {}); api('/activity/summary?days=7').then(setSum).catch(() => {}); search(); }, []); // eslint-disable-line react-hooks/exhaustive-deps
  const set = (k: keyof typeof F0) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => setF({ ...f, [k]: e.target.value });
  const bad = (x: Json) => x.status >= 400 || (x.status === 0 && /reject|fail|error/i.test(x.result || ''));
  return <>
    {sum && <div className="kpis">
      <div className="kpi"><div className="l">Actions · 7 days</div><div className="v">{sum.total}</div></div>
      <div className="kpi" style={{ ['--c' as string]: sum.errors ? 'var(--red)' : 'var(--green)' }}><div className="l">Errors / rejected</div><div className="v">{sum.errors}</div></div>
      {['WEB', 'HHT', 'EXT', 'SYSTEM'].map(k => <div key={k} className="kpi" style={{ ['--c' as string]: 'var(--violet)' }}><div className="l">{k}</div><div className="v">{sum.by_source?.[k] ?? 0}</div></div>)}
    </div>}
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Activity log</h2><div className="sub">Every action from the web, HHT, external API and the server itself</div>
      <form className="row" onSubmit={e => { e.preventDefault(); search(); }}>
        <label className="f">User<input value={f.user} onChange={set('user')} style={{ minWidth: 110 }} /></label>
        <label className="f">Plant<input value={f.plant} onChange={set('plant')} disabled={!!me.plant} style={{ minWidth: 70 }} /></label>
        <label className="f">Device<input value={f.device} onChange={set('device')} style={{ minWidth: 110 }} /></label>
        <label className="f">Action<select value={f.action} onChange={set('action')}><option value="">All</option>{acts.map(a => <option key={a}>{a}</option>)}</select></label>
        <label className="f">Source<select value={f.source} onChange={set('source')} style={{ minWidth: 90 }}><option value="">All</option>{['WEB', 'HHT', 'EXT', 'SYSTEM'].map(s => <option key={s}>{s}</option>)}</select></label>
        <label className="f">Result<select value={f.status} onChange={set('status')} style={{ minWidth: 90 }}><option value="">All</option><option value="ok">OK</option><option value="error">Errors</option></select></label>
        <label className="f">Ref / document<input value={f.ref} onChange={set('ref')} style={{ minWidth: 120 }} /></label>
        <label className="f">Text<input value={f.q} onChange={set('q')} style={{ minWidth: 110 }} /></label>
        <label className="f">From<input type="date" value={f.frm} onChange={set('frm')} /></label>
        <label className="f">To<input type="date" value={f.to} onChange={set('to')} /></label>
        <button className="btn">Search</button>
        <Btn onClick={() => open('/api/v1/activity/export.xlsx?' + qs())}>⬇ Excel</Btn>
      </form>
    </div>
    {r && <div className="card" style={{ marginBottom: 16 }}>
      <div className="small muted" style={{ marginBottom: 8 }}>{r.total} actions (showing {r.items.length})</div>
      <Table rows={r.items} empty="No actions match" cols={[['Time', 'ts'], ['Src', x => statusBadge(x.source)], ['User', 'user_id'], ['Plant', 'plant_code'], ['Device', 'device_id'], ['Action', x => <b>{x.action}</b>], ['Ref', 'ref'],
        ['Result', x => <span style={bad(x) ? { color: 'var(--red)', fontWeight: 600 } : undefined}>{x.status ? x.status + ' · ' : ''}{x.result}</span>], ['ms', 'duration_ms'], ['IP', 'ip'], ['Detail', x => <span className="muted small" title={x.detail ?? ''}>{(x.detail || '').slice(0, 90)}</span>]]} />
    </div>}
    {sum && <div className="grid" style={{ gridTemplateColumns: 'repeat(auto-fit, minmax(300px, 1fr))' }}>
      <div className="card"><h2>Last 7 days - by action</h2><div style={{ marginTop: 8 }}><Table rows={sum.by_action} cols={[['Action', 'action'], ['Count', 'count']]} /></div></div>
      <div className="card"><h2>By user</h2><div style={{ marginTop: 8 }}><Table rows={sum.by_user} cols={[['User', 'user'], ['Actions', 'count'], ['Last seen', x => fmt(x.last)]]} /></div></div>
      <div className="card"><h2>By device</h2><div style={{ marginTop: 8 }}><Table rows={sum.by_device} cols={[['Device', 'device'], ['Actions', 'count'], ['Last seen', x => fmt(x.last)]]} /></div></div>
    </div>}
  </>;
}

export function Reminders({ me }: { me: Me }) {
  const [r, setR] = useState<Json>(null); const [lg, setLg] = useState<Json[]>([]);
  const load = () => { api('/reminders').then(setR).catch(e => toast(e.message, true)); api<Json[]>('/reminders/log').then(setLg).catch(() => {}); };
  useEffect(load, []);
  const canRun = can(me, 'INTEGRATION_CONFIG', 'PLANT_USERS_ADMIN', 'LOGISTICS_APPROVE');
  const run = (force: boolean) => {
    if (force && !confirm('Send to EVERY customer with overdue pallets, ignoring the reminder interval?')) return;
    api<Json>('/reminders/run' + (force ? '?force=true' : ''), { method: 'POST' }).then(x => { toast(`Sent ${x.sent} · dry ${x.dry} · skipped ${x.skipped} · failed ${x.failed}`, x.failed > 0); load(); }).catch(e => toast(e.message, true));
  };
  if (!r) return <div className="empty">Loading…</div>;
  return <>
    <div className="kpis">
      <div className="kpi" style={{ ['--c' as string]: r.smtp.configured ? 'var(--green)' : 'var(--amber)' }} title={r.smtp.configured ? '' : 'SMTP not set in settings - emails are prepared, not sent'}><div className="l">Email</div><div className="v" style={{ fontSize: 22 }}>{r.smtp.configured ? 'ON' : 'DRY RUN'}</div><div className="d">{r.smtp.configured ? 'via ' + r.smtp.host : 'SMTP not set - prepared, not sent'}</div></div>
      <div className="kpi" style={{ ['--c' as string]: 'var(--violet)' }}><div className="l">Customers with overdue</div><div className="v">{r.items.length}</div></div>
      <div className="kpi" style={{ ['--c' as string]: 'var(--red)' }}><div className="l">Due to send now</div><div className="v">{r.items.filter((x: Json) => x.due).length}</div></div>
      <div className="kpi" style={{ ['--c' as string]: 'var(--orange)' }}><div className="l">Escalations</div><div className="v">{r.items.filter((x: Json) => x.kind === 'ESCALATION').length}</div></div>
      <div className="kpi"><div className="l">Last daily run · {String(r.smtp.run_hour).padStart(2, '0')}:00</div><div className="v" style={{ fontSize: 20 }}>{r.last_run ? fmt(r.last_run) : '—'}</div></div>
    </div>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>What would be sent<span style={{ flex: 1 }} />{canRun && <><Btn primary onClick={() => run(false)}>Send due reminders now</Btn> <Btn onClick={() => run(true)}>Force send all</Btn></>}</h2>
      <div className="sub">Settings live in the customer master (email to / cc, holding limit, remind every N days, escalation days); SMTP in the server settings.</div>
      <Table rows={r.items} empty="No customer has overdue pallets 👍" cols={[['Plant', 'plant'], ['Customer', 'customer'], ['Name', 'name'], ['Kind', x => statusBadge(x.kind)], ['Overdue / total', x => `${x.overdue} / ${x.total}`], ['Limit d', 'limit'], ['Every d', 'every'],
        ['To', x => x.to.join('; ') || <span className="b red">NO EMAIL</span>], ['Cc', x => x.cc.join('; ')], ['Last sent', x => fmt(x.last_sent)], ['Due now', x => x.due ? '✓' : '']]}
        actions={x => <Btn onClick={() => open(`/api/v1/reminders/preview/${x.plant}/${encodeURIComponent(x.customer)}`)}>Preview</Btn>} />
    </div>
    <div className="card">
      <h2>Email log</h2>
      <Table rows={lg} empty="No emails yet" cols={[['Time', 'ts'], ['Plant', 'plant_code'], ['Customer', 'customer_code'], ['Kind', 'kind'], ['To', 'to'], ['Pallets', x => `${x.overdue} / ${x.pallets}`], ['Status', x => statusBadge(x.status)], ['Note', 'error']]}
        actions={x => <Btn onClick={() => open(`/api/v1/reminders/log/${x.id}`)}>View</Btn>} />
    </div>
  </>;
}
