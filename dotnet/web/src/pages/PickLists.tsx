// Pick lists: Bench / GCS / empty-return lists with challan, approval, documents and LPNs. Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json, fmt, openT } from '../api';
import { can, toast, type Me, type Nav } from '../App';
import { statusBadge } from './Pallets';
import { Table, TxnTable, act, Btn } from '../ui';

export default function PickLists({ me, nav }: { me: Me; nav: Nav }) {
  const [rows, setRows] = useState<Json[] | null>(null); const [err, setErr] = useState('');
  const [q, setQ] = useState(''); const [st, setSt] = useState('OPEN_ALL');
  const [bench, setBench] = useState<Json>(null); const [lpns, setLpns] = useState<Json>(null);
  const benchMode = (me.picklist_source ?? 'BENCH') === 'BENCH';

  const load = () => api<Json[]>('/picklists').then(r => { setRows(r); setErr(''); }).catch(e => setErr(e.message));
  useEffect(() => {
    load(); const i = setInterval(load, 30000);
    if (benchMode && can(me, 'INTEGRATION_CONFIG', 'REPORTS_ALL')) api('/integrations/dispatch-bench').then(setBench).catch(() => {});
    return () => clearInterval(i);
  }, []); // eslint-disable-line react-hooks/exhaustive-deps

  const showLpns = (no: string) => api(`/picklists/${encodeURIComponent(no)}/lpns`).then(setLpns).catch(e => toast(e.message, true));
  const pdf = (u: string) => openT(u).catch(e => toast(e.message, true));
  const done = ['DISPATCHED', 'CANCELLED', 'CLOSED', 'LINKED'];
  const list = (rows ?? []).filter(r => (st === 'ALL' || (st === 'OPEN_ALL' ? !done.includes(r.status) : r.status === st))
    && (!q || [r.picklist_no, r.customer_code, r.part_no, r.vehicle_no, r.gcs_no, r.challan_no, r.invoice_no, r.ext_ref].join(' ').toLowerCase().includes(q.toLowerCase())));
  const statuses = [...new Set((rows ?? []).map(r => r.status as string))].sort();

  return <>
    {benchMode && <div className="card" style={{ marginBottom: 16, borderLeft: '5px solid var(--blue)' }}>
      <h2>Dispatch plans come from the Dispatch Planning Bench</h2>
      <div className="sub" style={{ marginBottom: 6 }}>Pick lists are planned and picked in the Bench and pulled here by themselves{bench ? ` every ${bench.settings?.bench_interval_sec ?? '?'} s` : ''}, and whenever an HHT syncs. AssetTrack creates only empty pallet returns, on the HHT at the Pallet Yard.
        {bench && <> Last pull: {fmt(bench.status?.last_ok) || 'never'}{bench.status?.last_error && <span className="err"> · error: {bench.status.last_error}</span>}</>}</div>
      {bench && can(me, 'INTEGRATION_CONFIG') && <Btn onClick={() => api<Json>('/integrations/dispatch-bench/pull', { method: 'POST' }).then(x => { toast(`Pulled: ${x.dispatches} dispatches · ${x.created} new · ${x.updated} updated`); load(); }).catch(e => toast(e.message, true))}>Pull from Bench now</Btn>}
    </div>}
    {!benchMode && can(me, 'PICKLIST_CREATE', 'EMPTY_RETURN') && <Release me={me} done={load} />}

    {lpns && <div className="card" style={{ marginBottom: 16, border: '2px solid #818cf8' }}>
      <h2>LPNs on {lpns.picklist.picklist_no} {statusBadge(lpns.picklist.status)} <span className="muted small">picked {lpns.picked_qty}/{lpns.picklist.part_qty}</span><span style={{ flex: 1 }} /><Btn onClick={() => setLpns(null)}>Close</Btn></h2>
      <Table rows={lpns.lpns} empty="No LPN picked yet" cols={[['LPN', 'lpn_no'], ['Pallet', 'pallet_no'], ['Part', 'part_no'], ['Qty', 'qty'], ['PDI', r => r.pdi_result ? statusBadge(r.pdi_result) : ''], ['Remarks', 'pdi_remarks'], ['Scanned', 'scanned_at'], ['User', 'user_id']]} />
      <h3 className="small muted" style={{ margin: '14px 0 6px' }}>RESERVED (NOT YET PICKED)</h3>
      <Table rows={lpns.reserved} empty="None reserved" cols={[['LPN', 'lpn_no'], ['Pallet', 'pallet_no'], ['Qty', 'qty'], ['Sub-inv', 'subinventory'], ['Reserved', 'reserved_at'], ['WMS', r => r.wms_missing ? statusBadge('MISSING') : '']]} />
      <h3 className="small muted" style={{ margin: '14px 0 6px' }}>EBS SUB-INVENTORY TRANSFERS</h3>
      <TxnTable rows={lpns.txns} />
    </div>}

    <div className="card">
      <h2>Pick lists</h2>
      <div className="sub">Refreshes every 30 s · documents open with a 2-minute link</div>
      <div className="row" style={{ marginBottom: 12 }}>
        <label className="f">Find<input value={q} onChange={e => setQ(e.target.value)} placeholder="Pick list, customer, part, vehicle, GCS, challan" style={{ minWidth: 300 }} /></label>
        <label className="f">Status<select value={st} onChange={e => setSt(e.target.value)}><option value="OPEN_ALL">All open</option><option value="ALL">All</option>{statuses.map(s => <option key={s}>{s}</option>)}</select></label>
        <span className="muted small" style={{ paddingBottom: 8 }}>{list.length} shown</span>
      </div>
      {err ? <div className="err">{err}</div> : !rows ? <div className="empty">Loading…</div> : <Table rows={list} rowKey={r => r.picklist_no} empty="No pick lists match" cols={[
        ['Pick list', r => <><b>{r.picklist_no}</b><div className="small muted">{fmt(r.created_at)}</div></>],
        ['Type', r => <div style={{ display: 'flex', gap: 4, flexWrap: 'wrap' }}>{statusBadge(r.dispatch_type || 'PALLET_ONLY')}
          {r.source === 'BENCH' || (r.ext_ref && r.source !== 'GCS') ? <span className="b blue" title={'Planned & picked on the Dispatch Planning Bench, dispatch ' + (r.ext_ref ?? '')}>BENCH {r.ext_ref}</span> : null}
          {r.load_point === 'YARD' && <span className="b amber" title="Empty return loaded by scanning at the Pallet Yard (HHT)">YARD LOAD</span>}
          {r.gcs_no && <span className="b violet" title={r.source === 'GCS' ? 'Loading sheet opened from the GCS inbox' : 'GCS joined with this Bench trip'}>GCS {r.gcs_no}</span>}
          {r.linked_picklist && <span className={'b ' + (r.status === 'LINKED' ? 'amber' : 'green')} title={r.status === 'LINKED' ? 'Joined - work continues on ' + r.linked_picklist : 'Joined with ' + r.linked_picklist}>🔗 {r.linked_picklist}</span>}</div>],
        ['Customer / to', r => <>{r.customer_code}{r.to_plant ? ' → ' + r.to_plant : ''}</>],
        ['Part', r => r.part_no ? `${r.part_no} × ${r.part_qty}` : ''], ['PO', 'po_number'],
        ['Pallets', r => `${r.scanned}/${r.qty}`, 'Scanned / planned'], ['Status', r => statusBadge(r.status)],
        ['SO / invoice', r => <>{r.so_number}{r.invoice_no && <div className="small">{r.invoice_no}</div>}</>],
        ['Challan', r => <>{r.challan_no}{r.ewaybill_no && <div className="small muted" title="E-way bill">{r.ewaybill_no}</div>}</>], ['Vehicle', 'vehicle_no']]}
        actions={r => <div style={{ display: 'flex', gap: 4 }}>
          {r.status === 'PDI_PENDING' && <Btn onClick={() => nav('pdi', r.picklist_no)}>PDI status</Btn>}
          {r.part_no && <Btn onClick={() => showLpns(r.picklist_no)}>LPNs</Btn>}
          {r.status === 'READY' && can(me, 'CHALLAN_REQUEST') && <Btn primary onClick={() => act(`/picklists/${r.picklist_no}/challan`, {}, load)}>{r.dispatch_type === 'EMPTY_RETURN' ? 'Challan + e-way bill' : r.part_no ? 'Fetch invoice + challan' : 'Challan'}</Btn>}
          {r.status === 'CHALLANED' && can(me, 'LOGISTICS_APPROVE') && <Btn primary onClick={() => { const v = prompt('Vehicle number'); if (v) act(`/picklists/${r.picklist_no}/approve`, { vehicle_no: v.trim().toUpperCase() }, load); }}>Approve</Btn>}
          {(r.challan_no || r.source === 'GCS') && <Btn title={r.challan_no ? '' : 'Loading not finished - opens WITHOUT the QR'} onClick={() => pdf(`/api/v1/picklists/${r.picklist_no}/challan.pdf`)}>📄 {r.challan_no ? 'Challan' : 'Challan (no QR)'}</Btn>}
          {r.gcs_no && r.source === 'GCS' && <Btn onClick={() => pdf(`/api/v1/picklists/${r.picklist_no}/gcs.pdf`)}>📄 {['APPROVED', 'DISPATCHED', 'CLOSED'].includes(r.status) ? 'GCS' : 'GCS (no QR)'}</Btn>}
          {r.gcs_no && r.source === 'GCS' && ['APPROVED', 'DISPATCHED'].includes(r.status) && <Btn title="Print again on the plant printer" onClick={() => api<Json>(`/picklists/${r.picklist_no}/gcs-print`, { method: 'POST' }).then(x => toast('GCS ' + x.print)).catch(e => toast(e.message, true))}>🖨</Btn>}
          {['OPEN', 'SO_PENDING', 'PDI_PENDING'].includes(r.status) && can(me, 'PICKLIST_CREATE', 'EMPTY_RETURN') && <Btn danger onClick={() => { if (confirm(`Cancel ${r.picklist_no} and release its pallets / LPN reservations?`)) act(`/picklists/${r.picklist_no}/cancel`, {}, load); }}>Cancel</Btn>}
        </div>} />}
    </div>
  </>;
}

function Release({ me, done }: { me: Me; done: () => void }) {
  const [bl, setBl] = useState<Json[]>([]); const [plants, setPlants] = useState<Json[]>([]);
  const [f, setF] = useState({ dispatch_type: 'CUSTOMER', blanket_id: '', part_qty: '', to_plant: '', customer_code: '', qty: '', transporter_code: '' });
  useEffect(() => { if (me.plant) api<Json[]>('/blankets?active_only=true').then(setBl).catch(() => {}); api<Json[]>('/plants').then(setPlants).catch(() => {}); }, [me.plant]);
  const set = (k: keyof typeof f) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => setF({ ...f, [k]: e.target.value });
  const part = ['CUSTOMER', 'STOCK_TRANSFER'].includes(f.dispatch_type);
  const go = () => {
    const b: Json = { dispatch_type: f.dispatch_type, qty: +f.qty, transporter_code: f.transporter_code || null };
    if (part) { b.blanket_id = +f.blanket_id || null; b.part_qty = +f.part_qty || null; } else if (f.dispatch_type === 'EMPTY_RETURN') b.to_plant = f.to_plant; else b.customer_code = f.customer_code;
    api<Json>('/picklists', { method: 'POST', body: b }).then(r => { toast(`${r.picklist_no} released` + (r.reserved_lpns ? ` · ${r.reserved_lpns.length} LPN reserved` : '') + (r.so_message ? ' · ' + r.so_message : '')); done(); }).catch(e => toast(e.message, true));
  };
  return <div className="card" style={{ marginBottom: 16 }}>
    <h2>Release pick list</h2>
    <div className="sub">Part dispatch: WMS stock must be fresh; the blanket order controls PO and schedule qty; LPNs are reserved FIFO. The sale order goes to EBS only after PDI and a confirmed sub-inventory transfer.</div>
    <div className="row">
      <label className="f">Dispatch type<select value={f.dispatch_type} onChange={set('dispatch_type')}><option value="CUSTOMER">Direct customer (invoice)</option><option value="STOCK_TRANSFER">Stock transfer (invoice)</option><option value="EMPTY_RETURN">Empty pallets to origin plant</option><option value="PALLET_ONLY">Pallets only (no parts)</option></select></label>
      {part && <label className="f" title="Open qty and free WMS stock are shown">Blanket / part / PO<select value={f.blanket_id} onChange={set('blanket_id')}><option value="">— select —</option>{bl.map(b => <option key={b.id} value={b.id}>{b.customer_code} · {b.part_no} · PO {b.po_number} · open {b.open_qty} · stock {b.free_stock}</option>)}</select></label>}
      {part && <label className="f">Part qty<input type="number" value={f.part_qty} onChange={set('part_qty')} /></label>}
      {f.dispatch_type === 'EMPTY_RETURN' && <label className="f">Origin plant<select value={f.to_plant} onChange={set('to_plant')}><option value="">—</option>{plants.filter(x => x.code !== me.plant).map(x => <option key={x.code} value={x.code}>{x.code} {x.name}</option>)}</select></label>}
      {f.dispatch_type === 'PALLET_ONLY' && <label className="f">Customer code<input value={f.customer_code} onChange={set('customer_code')} /></label>}
      <label className="f">Pallets<input type="number" value={f.qty} onChange={set('qty')} style={{ minWidth: 90 }} /></label>
      <label className="f">Transporter<input value={f.transporter_code} onChange={set('transporter_code')} /></label>
      <button className="btn" onClick={go} disabled={!f.qty}>Release pick list</button>
    </div>
  </div>;
}
