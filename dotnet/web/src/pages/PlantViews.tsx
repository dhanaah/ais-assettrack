// In-plant views: zones, plant position, missed scans, live transactions, gate inward register. Developed by RYZ Systems
import { useEffect, useRef, useState } from 'react';
import { api, Json, fmt } from '../api';
import { can, toast, type Me } from '../App';
import { statusBadge } from './Pallets';
import { Table, Btn } from '../ui';

/** Plant picker: plant users are fixed to their plant; central users choose. */
function usePlant(me: Me, allowAll = false): [string, React.ReactNode] {
  const [plants, setPlants] = useState<Json[]>([]); const [pl, setPl] = useState(me.plant ?? '');
  useEffect(() => { if (!me.plant) api<Json[]>('/plants').then(p => { setPlants(p); if (!allowAll) setPl(x => x || p[0]?.code || ''); }).catch(() => {}); }, [me.plant, allowAll]);   // central users start on the first plant
  const el = me.plant ? null : <label className="f">Plant<select value={pl} onChange={e => setPl(e.target.value)}><option value="">{allowAll ? 'All plants' : '— select —'}</option>{plants.map(p => <option key={p.code} value={p.code}>{p.code} · {p.name}</option>)}</select></label>;
  return [pl, el];
}

export function Zones({ me }: { me: Me }) {
  const [pl, pick] = usePlant(me); const [z, setZ] = useState<Json>(null);
  useEffect(() => {
    setZ(null); if (!pl) return;
    const load = () => api(`/zones?plant=${pl}`).then(setZ).catch(e => toast(e.message, true));
    load(); const i = setInterval(load, 30000); return () => clearInterval(i);
  }, [pl]);
  const rows = z ? Object.entries(z.zones as Record<string, Json>).map(([k, v]) => ({ zone: k, ...v })) : [];
  const tot = (k: string) => rows.reduce((s, r) => s + (r[k] ?? 0), 0);
  return <div className="card">
    <h2>Pallets in plant by zone</h2>
    <div className="sub">Routes scanned on the HHT: Pallet Yard → Production → FGWH / Packing, FGWH → Packing, Packing → Pallet Yard. Other-plant material is received at FGWH / Packing. The Pallet Yard holds EMPTY pallets only. Skipped steps appear under Missed scans. Refreshes every 30 s.</div>
    <div className="row" style={{ marginBottom: 12 }}>{pick}</div>
    {!pl ? <div className="empty">Select a plant</div> : !z ? <div className="empty">Loading…</div> : <>
      {z.yard_loaded_violations > 0 && <div className="err" style={{ fontWeight: 700, marginBottom: 10 }}>⚠ {z.yard_loaded_violations} LOADED pallet(s) shown in the Pallet Yard</div>}
      <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(200px, 1fr))', gap: 12, marginBottom: 14 }}>
        {rows.map(r => { const all = (r.LOADED ?? 0) + (r.EMPTY ?? 0); return <div key={r.zone} className="kpi" style={{ ['--c' as string]: r.zone.includes('YARD') ? 'var(--green)' : r.zone.includes('DISPATCH') ? 'var(--red)' : 'var(--blue)' }}>
          <div className="l">{r.zone.replace(/_/g, ' ')}</div><div className="v">{all}</div>
          <div className="d">{r.LOADED ?? 0} loaded · {r.EMPTY ?? 0} empty{r.other_plant ? ` · ${r.other_plant} other-plant` : ''}</div>
          <div style={{ height: 6, borderRadius: 3, background: 'var(--line)', marginTop: 6, overflow: 'hidden' }}><div style={{ width: `${all ? 100 * (r.LOADED ?? 0) / all : 0}%`, height: '100%', background: 'var(--btn)' }} /></div>
        </div>; })}
      </div>
      <Table rows={[...rows, { zone: 'TOTAL', LOADED: tot('LOADED'), EMPTY: tot('EMPTY'), other_plant: tot('other_plant') }]} cols={[['Zone', r => <b>{r.zone}</b>], ['Loaded', 'LOADED'], ['Empty', 'EMPTY'], ['Other-plant', 'other_plant', 'Pallets of other AIS plants here']]} />
    </>}
  </div>;
}

export function Position({ me }: { me: Me }) {
  const [pl, pick] = usePlant(me); const [r, setR] = useState<Json>(null);
  useEffect(() => { setR(null); if (pl) api(`/reports/plant-position?plant=${pl}`).then(setR).catch(e => toast(e.message, true)); }, [pl]);
  const K: [string, string, string][] = [['own_total', 'Own pallets', 'var(--blue)'], ['at_home', 'At home', 'var(--green)'], ['at_other_plants', 'At other plants', 'var(--amber)'], ['in_transit', 'In transit', 'var(--amber)'],
    ['at_customers', 'At customers', 'var(--violet)'], ['overdue', 'Overdue at customer', 'var(--red)'], ['damaged_repair', 'Damaged / repair', 'var(--red)'], ['other_plants_pallets_here', 'Other plants’ pallets here', 'var(--orange)']];
  const Sec = ({ t, children }: { t: string; children: React.ReactNode }) => <div className="card" style={{ marginBottom: 14 }}><h2 style={{ fontSize: 15.5 }}>{t}</h2><div style={{ marginTop: 8 }}>{children}</div></div>;
  return <>
    <div className="card" style={{ marginBottom: 14 }}><h2>Plant position - where are our pallets?</h2><div className="sub">{me.plant ? 'Plant ' + me.plant : 'Choose a plant'}</div><div className="row">{pick}</div></div>
    {!pl ? null : !r ? <div className="empty">Loading…</div> : <>
      <div className="kpis">{K.map(([k, l, c]) => <div key={k} className="kpi" style={{ ['--c' as string]: c }}><div className="l">{l}</div><div className="v" style={k === 'overdue' && r.summary[k] ? { color: 'var(--red)' } : undefined}>{r.summary[k]}</div></div>)}</div>
      <div className="grid g2e">
        <Sec t="At home - by zone"><Table rows={r.at_home} cols={[['Zone', 'zone'], ['Loaded', 'LOADED'], ['Empty', 'EMPTY'], ['On pick list', 'allocated']]} /></Sec>
        <Sec t="At customers"><Table rows={r.at_customers} empty="None" cols={[['Customer', 'customer'], ['Name', 'name'], ['Qty', 'qty'], ['Returning', 'in_return'], ['Max days', 'max_days'], ['Limit', 'limit'], ['Overdue', x => x.overdue ? <span className="b red">{x.overdue} OVERDUE</span> : '']]} /></Sec>
        <Sec t="Own pallets held at other plants"><Table rows={r.at_other_plants} empty="None" cols={[['Plant', 'plant'], ['Qty', 'qty'], ['Loaded', 'loaded'], ['Empty', 'empty'], ['Status', x => Object.entries(x.statuses ?? {}).map(([a, b]) => `${a} ${b}`).join(', ')]]} /></Sec>
        <Sec t={`Other plants’ pallets at ${pl}`}><Table rows={r.other_plants_here} empty="None" cols={[['Home plant', 'home_plant'], ['Qty', 'qty'], ['Loaded (in WIP)', 'loaded_in_wip'], ['Empty (to return)', 'empty_to_return']]} /></Sec>
        <Sec t="In transit"><Table rows={r.in_transit} empty="None" cols={[['Going to', 'destination'], ['Qty', 'qty']]} /></Sec>
      </div>
      <Sec t="Own pallets away from home (pallet list)"><Table rows={r.away_items} empty="None" cols={[['Pallet', 'pallet_no'], ['Tag', 'tag'], ['Status', x => statusBadge(x.status)], ['Where', 'where'], ['Load', x => x.load ? statusBadge(x.load) : ''], ['Doc', 'ref'], ['Since', x => fmt(x.since)], ['Days', 'days']]} /></Sec>
    </>}
  </>;
}

export function Misses({ me }: { me: Me }) {
  const [sum, setSum] = useState<Json[]>([]); const [rows, setRows] = useState<Json[] | null>(null);
  const [point, setPoint] = useState(''); const [openOnly, setOpenOnly] = useState(true);
  const load = () => {
    api<Json[]>('/scan-misses/summary').then(setSum).catch(() => {});
    api<Json[]>(`/scan-misses?open_only=${openOnly}` + (point ? '&point=' + encodeURIComponent(point) : '')).then(setRows).catch(e => toast(e.message, true));
  };
  useEffect(() => { load(); }, [openOnly]); // eslint-disable-line react-hooks/exhaustive-deps
  const resolve = (x: Json) => { const rs = prompt('Resolution / action taken'); if (rs) api(`/scan-misses/${x.id}/resolve`, { method: 'POST', body: { resolution: rs } }).then(() => { toast('Resolved'); load(); }).catch(e => toast(e.message, true)); };
  return <>
    {sum.length > 0 && <div className="kpis">{sum.map(x => <div key={x.missed_point + x.role} className="kpi" style={{ ['--c' as string]: x.open ? 'var(--red)' : 'var(--green)', cursor: 'pointer' }} title="Show only this point" onClick={() => { setPoint(x.missed_point); setTimeout(load); }}>
      <div className="l">{x.missed_point.replace(/_/g, ' ')}</div><div className="v">{x.open}</div><div className="d">{x.role ? 'should scan: ' + x.role : ''}</div></div>)}</div>}
    <div className="card">
      <h2>Missed scans</h2>
      <div className="sub">Every scan point checks what should have happened before it. A skipped scan is alerted on the device, corrected by itself when safe (or blocked when not), and recorded here with the role that should have scanned.</div>
      <form className="row" style={{ marginBottom: 12 }} onSubmit={e => { e.preventDefault(); load(); }}>
        <label className="f">Missed point<input value={point} onChange={e => setPoint(e.target.value)} placeholder="e.g. DOCK_SCAN" /></label>
        <label className="small" style={{ display: 'flex', gap: 6, alignItems: 'center', paddingBottom: 8 }}><input type="checkbox" style={{ minWidth: 0 }} checked={openOnly} onChange={e => setOpenOnly(e.target.checked)} />Open only</label>
        <button className="btn">Search</button>
      </form>
      {!rows ? <div className="empty">Loading…</div> : <Table rows={rows} empty="No missed scans 👍" cols={[['Time', 'ts'], ['Plant', 'plant_code'], ['Pallet', 'pallet_no'], ['LPN', 'lpn_no'], ['Found at', 'detected_at'], ['Missed scan', x => <b>{x.missed_point}</b>], ['Should scan', 'responsible_role'], ['Was', 'found_status'], ['Last doc', 'last_ref'], ['Now doc', 'current_ref'],
        ['Action', x => statusBadge(x.action)], ['Detail', x => <span className="wrap" style={{ display: 'inline-block', maxWidth: 280 }}>{x.message}</span>], ['By', 'user_id'], ['Resolved', x => x.resolved ? `${x.resolved_by}: ${x.resolution}` : '']]}
        actions={x => !x.resolved && can(me, 'RECONCILE_CLOSE', 'PLANT_USERS_ADMIN', 'PICKLIST_CREATE') ? <Btn onClick={() => resolve(x)}>Resolve</Btn> : null} />}
    </div>
  </>;
}

export function Live({ me }: { me: Me }) {
  const [pl, pick] = usePlant(me, true); const [rows, setRows] = useState<Json[]>([]); const [st, setSt] = useState(''); const [paused, setPaused] = useState(false);
  const last = useRef(0);
  useEffect(() => {
    last.current = 0; setRows([]);
    const poll = () => api<Json[]>(`/reports/live?after_id=${last.current}` + (pl ? '&plant=' + pl : '')).then(r => {
      if (r.length) { last.current = r[0].id; setRows(x => [...r, ...x].slice(0, 300)); }
      setSt('updated ' + new Date().toLocaleTimeString());
    }).catch(e => setSt(e.message));
    poll(); const i = setInterval(() => { if (!paused) poll(); }, 10000); return () => clearInterval(i);
  }, [pl, paused]);
  return <div className="card">
    <h2>Live transactions <span className="muted small" style={{ fontWeight: 400 }}>{st} · {rows.length} shown</span><span style={{ flex: 1 }} /><Btn onClick={() => setPaused(!paused)}>{paused ? '▶ Resume' : '⏸ Pause'}</Btn></h2>
    <div className="sub">Every HHT scan and movement appears here within 10 seconds · newest first · last 300 kept</div>
    <div className="row" style={{ marginBottom: 12 }}>{pick}</div>
    <Table rows={rows} rowKey={r => String(r.id)} empty="Waiting for movements…" cols={[['Time', 'ts'], ['Pallet', 'pallet_no'], ['Event', x => <b>{x.event}</b>], ['From', x => x.from ? statusBadge(x.from) : ''], ['To', x => x.to ? statusBadge(x.to) : ''], ['Plant', 'plant'], ['Customer', 'customer'], ['Doc', 'ref'], ['User', 'user'], ['Device', 'device'], ['Remarks', 'remarks']]} />
  </div>;
}

const KIND: Record<string, string> = { SLIP_A: 'Return slip A (scanned)', SLIP_B: 'Return slip B (made at gate)', CHALLAN: 'Other-plant challan' };
export function Gate() {
  const [days, setDays] = useState(7); const [rows, setRows] = useState<Json[] | null>(null);
  useEffect(() => { setRows(null); api<Json[]>(`/gate-entries?days=${days}`).then(setRows).catch(e => toast(e.message, true)); }, [days]);
  return <div className="card">
    <h2>Gate inward register</h2>
    <div className="sub">Every vehicle bringing pallets in is registered at the IN gate: Option A slip scanned, Option B slip made at the gate, or another AIS plant's challan scanned.</div>
    <div className="row" style={{ marginBottom: 12 }}>
      <label className="f">Period<select value={days} onChange={e => setDays(+e.target.value)}>{[1, 7, 30, 90].map(d => <option key={d} value={d}>{d === 1 ? 'Today' : `Last ${d} days`}</option>)}</select></label>
      {rows && <span className="muted small" style={{ paddingBottom: 8 }}>{rows.length} inward vehicle(s) · {rows.reduce((a, x) => a + (x.qty || 0), 0)} pallets</span>}
    </div>
    {!rows ? <div className="empty">Loading…</div> : <Table rows={rows} empty="No inward vehicles in this period" cols={[['Gate entry', x => <b>{x.entry_no}</b>], ['Time', 'created_at'], ['Plant', 'plant_code'], ['Inward on', x => KIND[x.kind] ?? x.kind], ['Document', 'ref_no'], ['From', 'from_party'], ['Vehicle', 'vehicle_no'], ['Pallets', 'qty'],
      ['GCS-IN', x => x.gcs_in_no || <span className="b amber" title="Waiting to be sent to EBS - retried every 5 minutes">QUEUED</span>], ['Yard', x => statusBadge(x.yard_status)], ['By', 'created_by']]} />}
  </div>;
}
