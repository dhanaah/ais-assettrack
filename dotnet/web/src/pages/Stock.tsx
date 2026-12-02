// WMS stock & LPN: stock age, upload / pull from EBS, reserved LPN control, LPN search with release, upload history. Developed by RYZ Systems
import { useEffect, useRef, useState } from 'react';
import { api, Json, fmt, openT } from '../api';
import { can, toast, type Me } from '../App';
import { statusBadge } from './Pallets';
import { Table, Btn } from '../ui';

const LIVE = 'AVAILABLE,RESERVED,PICKED,PDI_OK,MISSING';

export default function Stock({ me }: { me: Me }) {
  const [w, setW] = useState<Json>(null); const [plants, setPlants] = useState<Json[]>([]); const [plant, setPlant] = useState(me.plant ?? '');
  const [res, setRes] = useState<Json[] | null>(null); const [ups, setUps] = useState<Json[]>([]); const [warn, setWarn] = useState<string[]>([]);
  const [f, setF] = useState({ part: '', pallet: '', picklist: '', status: '', flagged: false }); const [lpns, setLpns] = useState<Json[] | null>(null);
  const file = useRef<HTMLInputElement>(null);
  const pq = plant && !me.plant ? '?plant=' + plant : '';

  const loadAll = () => {
    if (me.plant) api('/wms/status').then(setW).catch(() => {});
    api<Json[]>('/reservations').then(setRes).catch(() => setRes([]));
    api<Json[]>('/wms/uploads').then(setUps).catch(() => {});
  };
  const search = () => {
    const q = new URLSearchParams(); if (f.part) q.set('part', f.part); if (f.pallet) q.set('pallet', f.pallet); if (f.picklist) q.set('picklist', f.picklist);
    q.set('status', f.status || LIVE); if (f.flagged) q.set('flagged', 'true');
    api<Json[]>('/lpns?' + q).then(setLpns).catch(e => toast(e.message, true));
  };
  useEffect(() => { loadAll(); search(); if (!me.plant) api<Json[]>('/plants').then(setPlants).catch(() => {}); }, []); // eslint-disable-line react-hooks/exhaustive-deps

  const result = (r: Json) => { toast(`${r.batch_id}: ${r.rows} rows · new ${r.new} · updated ${r.updated} · protected ${r.protected} · missing ${r.missing}`); setWarn(r.warnings ?? []); loadAll(); search(); };
  const needPlant = () => { if (!me.plant && !plant) { toast('Select the plant first', true); return true; } return false; };
  const upload = () => {
    if (needPlant()) return; const fl = file.current?.files?.[0]; if (!fl) { toast('Choose the WMS file first', true); return; }
    const fd = new FormData(); fd.append('file', fl);
    api('/wms/upload' + pq, { method: 'POST', body: fd }).then(result).catch(e => toast(e.message, true));
  };
  const pull = () => { if (!needPlant()) api('/wms/pull' + pq, { method: 'POST' }).then(result).catch(e => toast(e.message, true)); };
  const release = (x: Json) => {
    const pin = prompt('Supervisor PIN'); if (!pin) return; const reason = prompt('Reason') ?? '';
    api(`/lpns/${encodeURIComponent(x.lpn_no)}/release`, { method: 'POST', body: { supervisor_pin: pin, reason } }).then(() => { toast('Released'); search(); loadAll(); }).catch(e => toast(e.message, true));
  };
  const set = (k: keyof typeof f) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => setF({ ...f, [k]: e.target.type === 'checkbox' ? (e.target as HTMLInputElement).checked : e.target.value });

  return <>
    {w && <div className="kpis">
      <div className="kpi" style={{ ['--c' as string]: w.stale ? 'var(--red)' : 'var(--green)' }} title="Pick lists need fresh stock"><div className="l">WMS stock age (limit {w.limit_hours} h)</div><div className="v" style={w.stale ? { color: 'var(--red)' } : undefined}>{w.age_hours == null ? 'never' : w.age_hours + ' h'}</div></div>
      <div className="kpi"><div className="l">Last source</div><div className="v" style={{ fontSize: 22 }}>{w.source || '—'}</div></div>
      <div className="kpi"><div className="l">Last upload</div><div className="v" style={{ fontSize: 22 }}>{fmt(w.last_upload) || '—'}</div></div>
    </div>}
    {can(me, 'WMS_UPLOAD') && <div className="card" style={{ marginBottom: 16 }}>
      <h2>Upload latest WMS stock</h2>
      <div className="sub">Full on-hand snapshot of the plant. Columns: LPN, PART_NO, QTY, SUBINVENTORY, LOCATOR, PALLET_NO (optional), PART_DESC. Picked / PDI LPNs are protected - an upload never changes them; reserved LPNs keep their reservation and are flagged if missing from WMS.</div>
      <div className="row">
        {!me.plant && <label className="f">Plant<select value={plant} onChange={e => setPlant(e.target.value)}><option value="">— select plant —</option>{plants.map(p => <option key={p.code} value={p.code}>{p.code} {p.name}</option>)}</select></label>}
        <label className="f">WMS on-hand (.xlsx / .csv)<input type="file" ref={file} accept=".xlsx,.csv" /></label>
        <button className="btn" onClick={upload}>Upload WMS stock</button>
        <Btn onClick={pull} title="Read on-hand straight from Oracle EBS">Pull from EBS</Btn>
        <Btn onClick={() => openT('/api/v1/wms/template', false).catch(e => toast(e.message, true))}>Template</Btn>
      </div>
      {warn.length > 0 && <pre className="small" style={{ background: 'var(--soft)', padding: 10, borderRadius: 8, maxHeight: 200, overflow: 'auto' }}>{warn.join('\n')}</pre>}
    </div>}
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Reserved LPN control</h2>
      <div className="sub">LPNs reserved for open pick lists · flagged when missing from the latest WMS stock</div>
      {res ? <Table rows={res} empty="No reservations" cols={[['Pick list', 'picklist_no'], ['Status', r => statusBadge(r.status)], ['Customer', 'customer'], ['Part', 'part_no'], ['Need', 'part_qty'], ['Reserved LPN', 'reserved_lpn'], ['Reserved qty', 'reserved_qty'], ['Picked LPN', 'picked_lpn'], ['Picked qty', 'picked_qty'], ['Oldest (h)', 'oldest_hours'], ['Not in WMS', r => r.wms_missing ? <span className="b red">{r.wms_missing} MISSING</span> : '']]} /> : <div className="empty">Loading…</div>}
    </div>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>LPNs</h2>
      <form className="row" style={{ marginBottom: 12 }} onSubmit={e => { e.preventDefault(); search(); }}>
        <label className="f">Part<input value={f.part} onChange={set('part')} /></label>
        <label className="f">Pallet<input value={f.pallet} onChange={set('pallet')} /></label>
        <label className="f">Pick list<input value={f.picklist} onChange={set('picklist')} /></label>
        <label className="f">Status<select value={f.status} onChange={set('status')}><option value="">All live</option>{['AVAILABLE', 'RESERVED', 'PICKED', 'PDI_OK', 'REJECTED', 'DISPATCHED', 'MISSING'].map(s => <option key={s}>{s}</option>)}</select></label>
        <label className="small" style={{ display: 'flex', gap: 6, alignItems: 'center', paddingBottom: 8 }} title="Only LPNs with a problem (missing in WMS, sub-inventory differs…)"><input type="checkbox" style={{ minWidth: 0 }} checked={f.flagged} onChange={set('flagged')} />Flagged only</label>
        <button className="btn">Search</button>
      </form>
      {lpns ? <><div className="small muted" style={{ marginBottom: 6 }}>{lpns.length} LPN</div><Table rows={lpns} empty="No LPN matches" cols={[['LPN', 'lpn_no'], ['Part', 'part_no'], ['Qty', 'qty'], ['Sub-inv', 'subinventory'], ['WMS sub-inv', 'wms_subinventory'], ['Locator', 'locator'], ['Pallet', 'pallet_no'], ['Status', r => statusBadge(r.status)], ['Reserved for', 'reserved_for'], ['Res. hours', 'reserved_hours'], ['Pick list', 'picklist_no'], ['EBS txn', r => r.txn_state ? statusBadge(r.txn_state) : ''], ['WMS', r => r.wms_missing ? statusBadge('MISSING') : ''], ['Seen', 'wms_seen_at']]}
        actions={x => x.status === 'RESERVED' && can(me, 'PICKLIST_CREATE') ? <Btn onClick={() => release(x)} title="Free the reservation (supervisor PIN)">Release</Btn> : null} /></> : <div className="empty">Loading…</div>}
    </div>
    <div className="card">
      <h2>Upload history</h2>
      <Table rows={ups} empty="No uploads yet" cols={[['Batch', 'batch_id'], ['Plant', 'plant_code'], ['Source', 'source'], ['Time', 'ts'], ['Rows', 'rows'], ['New', 'new_lpns'], ['Updated', 'updated'], ['Protected', 'protected'], ['Missing', 'missing'], ['User', 'user_id'],
        ['Notes', r => { const l = (r.summary || '').split('\n').filter(Boolean); return <span className="muted" title={r.summary || ''}>{l.length > 1 ? l.length + ' warnings' : l[0] ?? ''}</span>; }]]} />
    </div>
  </>;
}
