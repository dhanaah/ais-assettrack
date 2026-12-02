// Blanket orders (SO master) and sub-inventory rules after PDI. Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json, fmt } from '../api';
import { can, toast, type Me } from '../App';
import { Table, Btn } from '../ui';

const B0 = { id: null as number | null, plant_code: '', dispatch_type: 'CUSTOMER', customer_code: '', to_plant: '', part_no: '', customer_part_no: '', blanket_no: '', po_number: '', schedule_qty: '', valid_from: '', valid_to: '', active: true };
const R0 = { plant_code: '', customer_code: '', part_no: '', ok_subinv: '', ok_locator: '', reject_subinv: '' };

export default function Blankets({ me }: { me: Me }) {
  const [bl, setBl] = useState<Json[] | null>(null); const [rules, setRules] = useState<Json[]>([]);
  const [b, setB] = useState<typeof B0 | null>(null); const [r, setR] = useState({ ...R0, plant_code: me.plant ?? '' });
  const [q, setQ] = useState('');
  const edit = can(me, 'BLANKET_MASTER');
  const load = () => { api<Json[]>('/blankets').then(setBl).catch(e => toast(e.message, true)); api<Json[]>('/subinv-rules').then(setRules).catch(() => {}); };
  useEffect(load, []);
  const saveB = () => {
    if (!b) return;
    const d: Json = { ...b, schedule_qty: +b.schedule_qty };
    ['valid_from', 'valid_to', 'to_plant', 'customer_part_no'].forEach(k => { if (!d[k]) d[k] = null; });
    api('/blankets', { method: 'POST', body: d }).then(() => { toast('Blanket saved'); setB(null); load(); }).catch(e => toast(e.message, true));
  };
  const saveR = () => api('/subinv-rules', { method: 'POST', body: r }).then(() => { toast('Rule saved'); setR({ ...R0, plant_code: me.plant ?? '' }); load(); }).catch(e => toast(e.message, true));
  const sb = (k: keyof typeof B0) => (e: React.ChangeEvent<HTMLInputElement | HTMLSelectElement>) => b && setB({ ...b, [k]: e.target.type === 'checkbox' ? (e.target as HTMLInputElement).checked : e.target.value });
  const sr = (k: keyof typeof R0) => (e: React.ChangeEvent<HTMLInputElement>) => setR({ ...r, [k]: e.target.value });
  const list = (bl ?? []).filter(x => !q || [x.customer_code, x.part_no, x.customer_part_no, x.po_number, x.blanket_no].join(' ').toLowerCase().includes(q.toLowerCase()));

  return <>
    {b && <div className="card" style={{ marginBottom: 16, border: '2px solid #818cf8' }}>
      <h2>{b.id ? 'Edit blanket' : 'Add blanket'}<span style={{ flex: 1 }} /><Btn onClick={() => setB(null)}>Close</Btn></h2>
      <div className="sub">The blanket controls PO and schedule qty for part dispatch. Bulk load: classic console ▸ Import ▸ sheet 8_Blanket_Orders.</div>
      <div className="row">
        <label className="f">Plant<input value={b.plant_code} onChange={sb('plant_code')} disabled={!!me.plant} style={{ minWidth: 90 }} /></label>
        <label className="f">Type<select value={b.dispatch_type} onChange={sb('dispatch_type')}><option>CUSTOMER</option><option>STOCK_TRANSFER</option></select></label>
        <label className="f">Customer code<input value={b.customer_code} onChange={sb('customer_code')} /></label>
        {b.dispatch_type === 'STOCK_TRANSFER' && <label className="f">To plant<input value={b.to_plant} onChange={sb('to_plant')} style={{ minWidth: 90 }} /></label>}
        <label className="f">Part no<input value={b.part_no} onChange={sb('part_no')} /></label>
        <label className="f">Customer part<input value={b.customer_part_no} onChange={sb('customer_part_no')} /></label>
        <label className="f">Blanket no<input value={b.blanket_no} onChange={sb('blanket_no')} /></label>
        <label className="f">PO number<input value={b.po_number} onChange={sb('po_number')} /></label>
        <label className="f">Schedule qty<input type="number" value={b.schedule_qty} onChange={sb('schedule_qty')} style={{ minWidth: 100 }} /></label>
        <label className="f">Valid from<input type="date" value={b.valid_from} onChange={sb('valid_from')} /></label>
        <label className="f">Valid to<input type="date" value={b.valid_to} onChange={sb('valid_to')} /></label>
        <label className="small" style={{ display: 'flex', gap: 6, alignItems: 'center', paddingBottom: 8 }}><input type="checkbox" style={{ minWidth: 0 }} checked={b.active} onChange={sb('active')} />Active</label>
        <button className="btn" onClick={saveB} disabled={!b.plant_code || !b.part_no || !b.schedule_qty}>Save blanket</button>
      </div>
    </div>}
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Blanket orders (SO master)<span style={{ flex: 1 }} />{edit && <Btn primary onClick={() => setB({ ...B0, plant_code: me.plant ?? '' })}>+ Add blanket</Btn>}</h2>
      <div className="sub">Open = schedule - released · free stock = WMS stock not reserved</div>
      <div className="row" style={{ marginBottom: 12 }}><label className="f">Find<input value={q} onChange={e => setQ(e.target.value)} placeholder="Customer, part, PO, blanket" style={{ minWidth: 260 }} /></label></div>
      {!bl ? <div className="empty">Loading…</div> : <Table rows={list} empty="No blankets" cols={[['Plant', 'plant_code'], ['Type', 'dispatch_type'], ['Customer', 'customer_code'], ['To plant', 'to_plant'], ['Part', x => <b>{x.part_no}</b>], ['Cust part', 'customer_part_no'], ['Blanket', 'blanket_no'], ['PO', 'po_number'],
        ['Schedule', 'schedule_qty'], ['Released', 'released_qty'], ['Open', x => <b style={{ color: x.open_qty <= 0 ? 'var(--red)' : undefined }}>{x.open_qty}</b>], ['Free stock', 'free_stock'], ['Valid', x => `${fmt(x.valid_from).slice(0, 9)} – ${fmt(x.valid_to).slice(0, 9)}`], ['Active', x => x.active ? '✓' : '']]}
        actions={x => edit ? <Btn onClick={() => { setB({ ...B0, ...Object.fromEntries(Object.entries(x).filter(([k]) => k in B0).map(([k, v]) => [k, v ?? (k === 'active' ? false : '')])), valid_from: (x.valid_from ?? '').slice(0, 10), valid_to: (x.valid_to ?? '').slice(0, 10), schedule_qty: String(x.schedule_qty ?? '') }); scrollTo(0, 0); }}>Edit</Btn> : null} />}
    </div>
    <div className="card">
      <h2>Sub-inventory rules (after PDI)</h2>
      <div className="sub">Where PDI-OK and rejected LPNs move in EBS. The most specific rule wins: customer + part › customer › part › plant default. Bulk: sheet 9_SubInv_Rules.</div>
      <Table rows={rules} empty="No rules" cols={[['Plant', 'plant_code'], ['Customer', x => x.customer_code || <span className="muted">any</span>], ['Part', x => x.part_no || <span className="muted">any</span>], ['OK → sub-inv', 'ok_subinv'], ['OK locator', 'ok_locator'], ['Reject → sub-inv', 'reject_subinv'], ['Active', x => x.active ? '✓' : '']]} />
      {edit && <div className="row" style={{ marginTop: 14 }}>
        <label className="f">Plant<input value={r.plant_code} onChange={sr('plant_code')} disabled={!!me.plant} style={{ minWidth: 90 }} /></label>
        <label className="f">Customer (blank = any)<input value={r.customer_code} onChange={sr('customer_code')} /></label>
        <label className="f">Part (blank = any)<input value={r.part_no} onChange={sr('part_no')} /></label>
        <label className="f">OK sub-inv<input value={r.ok_subinv} onChange={sr('ok_subinv')} /></label>
        <label className="f">OK locator<input value={r.ok_locator} onChange={sr('ok_locator')} /></label>
        <label className="f">Reject sub-inv<input value={r.reject_subinv} onChange={sr('reject_subinv')} /></label>
        <button className="btn" onClick={saveR} disabled={!r.plant_code || !r.ok_subinv}>Add rule</button>
      </div>}
    </div>
  </>;
}
