// Pallets: filter and find pallets; a row opens the pallet timeline. Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json, fmt, daysSince, n } from '../api';
import type { Me, Nav } from '../App';

const COLORS: Record<string, string> = {
  AVAILABLE: 'green', OK: 'green', ACCEPTED: 'green', PDI_OK: 'green', REJECT: 'red', REJECTED: 'red', IN_USE: 'blue', LOADED: 'blue', IN_TRANSIT: 'amber', AT_CUSTOMER: 'violet', IN_RETURN: 'violet', RETURNED: 'green',
  DAMAGED: 'red', UNDER_REPAIR: 'amber', DISCONTINUED: 'grey', LOST: 'red',
};
export const STATUSES = Object.keys(COLORS);
export function statusBadge(s?: string | null, title?: string) {
  const k = String(s ?? '').toUpperCase();
  const c = COLORS[k] ?? (/REJECT|STOP|MISS|FAIL|DAMAGE/.test(k) ? 'red' : /PDI|HOLD|PEND/.test(k) ? 'amber' : /RETURN|RECEIV/.test(k) ? 'violet' : /LOAD|GCS|DISPATCH/.test(k) ? 'blue' : 'grey');
  return <span className={'b ' + c} title={title}>{k.replace(/_/g, ' ') || '-'}</span>;
}

export default function Pallets({ me, nav, status: st0 }: { me: Me; nav: Nav; status?: string }) {
  const [plants, setPlants] = useState<Json[]>([]);
  const [f, setF] = useState({ plant: me.plant ?? '', status: st0 ?? '', q: '', load: '' });
  const [res, setRes] = useState<{ total: number; items: Json[] } | null>(null);
  const [err, setErr] = useState(''); const [busy, setBusy] = useState(false); const [limit, setLimit] = useState(200);

  useEffect(() => { if (!me.plant) api<Json[]>('/plants').then(setPlants).catch(() => {}); }, [me.plant]);
  const load = (lim = limit) => {
    setBusy(true);
    const qs = new URLSearchParams({ limit: String(lim) }); Object.entries(f).forEach(([k, v]) => v && qs.set(k, v));
    api<{ total: number; items: Json[] }>('/pallets?' + qs).then(r => { setRes(r); setErr(''); }).catch(e => setErr(e.message)).finally(() => setBusy(false));
  };
  useEffect(() => { const t = setTimeout(() => load(), f.q ? 300 : 0); return () => clearTimeout(t); }, [f]); // eslint-disable-line react-hooks/exhaustive-deps
  const set = (k: keyof typeof f) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => setF({ ...f, [k]: e.target.value });

  return <>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Pallets</h2>
      <div className="sub">Filter, then click a pallet to see every movement. Register, tags and discontinue stay in the classic console for now.</div>
      <div className="row">
        {!me.plant && <label className="f" title="Pallets owned by or now at this plant">Plant<select value={f.plant} onChange={set('plant')}><option value="">All plants</option>{plants.map(p => <option key={p.code} value={p.code}>{p.code} · {p.name}</option>)}</select></label>}
        <label className="f">Status<select value={f.status} onChange={set('status')}><option value="">All</option>{STATUSES.map(s => <option key={s} value={s}>{s.replace(/_/g, ' ')}</option>)}</select></label>
        <label className="f" title="LOADED = carrying glass, EMPTY = empty pallet">Load<select value={f.load} onChange={set('load')}><option value="">Any</option><option>LOADED</option><option>EMPTY</option></select></label>
        <label className="f" title="Part of the pallet number or tag - searches as you type">Search<input value={f.q} onChange={set('q')} placeholder="Pallet no or tag" style={{ minWidth: 220 }} /></label>
        <a className="btn ghost" href={`/api/v1/reports/export/pallets.xlsx${f.plant ? '?plant=' + f.plant : ''}`} onClick={e => { e.preventDefault(); download(f.plant); }} title="All pallets of the plant as Excel">⬇ Excel</a>
      </div>
    </div>
    <div className="card">
      {err ? <div className="err">{err}</div> : !res ? <div className="empty">Loading…</div> : <>
        <div className="small muted" style={{ marginBottom: 8 }}>{n(res.total)} pallets{res.total > res.items.length ? ` · showing first ${res.items.length}` : ''}{busy ? ' · loading…' : ''}</div>
        {res.items.length === 0 ? <div className="empty">No pallets match</div> : <div style={{ overflowX: 'auto' }}><table>
          <thead><tr><th>Pallet no</th><th>Status</th><th>Home</th><th>At</th><th>Type</th><th>Tag</th><th>Load</th><th>Zone</th><th>Customer</th><th title="Days since dispatch">Dispatched</th><th>Challan</th></tr></thead>
          <tbody>{res.items.map(p => <tr key={p.pallet_no} className="click" onClick={() => nav('timeline', p.pallet_no)} title="Open timeline">
            <td><b>{p.pallet_no}</b></td><td>{statusBadge(p.status)}</td><td>{p.home_plant}</td><td>{p.location_plant}</td><td>{p.pallet_type}</td><td>{p.current_tag}</td>
            <td>{p.load_state}</td><td>{p.zone}</td><td>{p.customer_code}</td>
            <td>{p.dispatch_date ? <>{fmt(p.dispatch_date, false)} <span className="muted small">{daysSince(p.dispatch_date)} d</span></> : ''}</td><td>{p.challan_ref}</td></tr>)}</tbody>
        </table></div>}
        {res.total > res.items.length && <div style={{ textAlign: 'center', marginTop: 12 }}><button className="btn ghost" onClick={() => { const l = limit + 500; setLimit(l); load(l); }}>Show more</button></div>}
      </>}
    </div>
  </>;
}

/** Excel download with a 2-minute ticket (the sign-in token never goes in a link). */
async function download(plant: string) {
  const t = await api<Json>('/auth/ticket', { method: 'POST' });
  location.href = `/api/v1/reports/export/pallets.xlsx?tok=${encodeURIComponent(t.ticket)}${plant ? '&plant=' + plant : ''}`;
}
