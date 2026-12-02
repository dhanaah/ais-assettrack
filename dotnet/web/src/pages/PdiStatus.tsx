// PDI status: LPN results of a pick list waiting for QA, its EBS transfers, and every transfer not yet confirmed. Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json } from '../api';
import { can, toast, type Me, type Nav } from '../App';
import { statusBadge } from './Pallets';
import { Table, TxnTable, Btn } from '../ui';

export default function PdiStatus({ me, nav, picklist }: { me: Me; nav: Nav; picklist?: string }) {
  const [pls, setPls] = useState<Json[]>([]); const [d, setD] = useState<Json>(null); const [tx, setTx] = useState<Json[] | null>(null);
  const loadTx = () => api<Json[]>('/lpn-txns?status=PENDING,SENT,FAILED').then(setTx).catch(() => setTx([]));
  useEffect(() => {
    Promise.all([api<Json[]>('/picklists?status=PDI_PENDING'), api<Json[]>('/picklists?status=PDI_TXN_PENDING')]).then(([a, b]) => setPls([...a, ...b])).catch(() => {});
    loadTx();
  }, []);
  useEffect(() => { setD(null); if (picklist) api(`/picklists/${encodeURIComponent(picklist)}/lpns`).then(setD).catch(e => toast(e.message, true)); }, [picklist]);
  const left = d ? d.lpns.filter((x: Json) => !x.pdi_result).length : 0;

  return <>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>PDI status</h2>
      <div className="sub">QA records OK / Reject on the HHT (PDI Check). OK LPNs move to the customer / part sub-inventory and rejects to the reject sub-inventory by EBS API, each confirmed twice (EBS accepted + on-hand verified). The sale order goes to EBS after that.</div>
      <div className="row">
        <label className="f">Pick list<select value={picklist ?? ''} onChange={e => nav('pdi', e.target.value || undefined)} style={{ minWidth: 420 }}>
          <option value="">— select —</option>{pls.map(p => <option key={p.picklist_no} value={p.picklist_no}>{p.picklist_no} · {p.status} · {p.customer_code} · {p.part_no} × {p.part_qty}</option>)}</select></label>
        <span className="muted small" style={{ paddingBottom: 8 }}>{pls.length} pick list(s) waiting for PDI</span>
      </div>
      {d && <div style={{ marginTop: 14 }}>
        <div className="small" style={{ marginBottom: 8 }}><b>{d.lpns.length}</b> LPN · <b>{left}</b> waiting for QA on the HHT {statusBadge(d.picklist.status)}</div>
        <Table rows={d.lpns} empty="No LPN picked yet" cols={[['LPN', 'lpn_no'], ['Pallet', 'pallet_no'], ['Part', 'part_no'], ['Qty', 'qty'], ['Result', r => r.pdi_result ? statusBadge(r.pdi_result) : '—'], ['Remarks', 'pdi_remarks']]} />
        <h3 className="small muted" style={{ margin: '14px 0 6px' }}>EBS SUB-INVENTORY TRANSFERS</h3>
        <TxnTable rows={d.txns} />
      </div>}
    </div>
    <div className="card">
      <h2>EBS transfers not yet confirmed ({tx?.length ?? '…'}) <span style={{ flex: 1 }} />
        {can(me, 'INTEGRATION_CONFIG') && <Btn onClick={() => api<Json>('/lpn-txns/retry', { method: 'POST' }).then(r => { toast('Retry: ' + JSON.stringify(r)); loadTx(); }).catch(e => toast(e.message, true))} title="Send pending / failed transfers to EBS again now (also runs every 5 minutes)">Retry now</Btn>}</h2>
      <div className="sub">Pending, sent or failed transfers across pick lists · retried by the server every 5 minutes</div>
      {tx ? <TxnTable rows={tx} /> : <div className="empty">Loading…</div>}
    </div>
  </>;
}
