// Return slips: list, lines with exceptions (resolve), customer document photos and what was read from them, slip print. Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json, fmt, openT, blobUrl } from '../api';
import { can, toast, type Me } from '../App';
import { statusBadge } from './Pallets';
import { Table, Btn } from '../ui';

export default function Slips({ me }: { me: Me }) {
  const [rows, setRows] = useState<Json[] | null>(null); const [err, setErr] = useState('');
  const [q, setQ] = useState(''); const [openOnly, setOpenOnly] = useState(true); const [d, setD] = useState<Json>(null);
  const load = () => api<Json[]>('/slips').then(r => { setRows(r); setErr(''); }).catch(e => setErr(e.message));
  useEffect(() => { load(); }, []);
  const show = (no: string) => api(`/slips/${encodeURIComponent(no)}`).then(r => { setD(r); scrollTo(0, 0); }).catch(e => toast(e.message, true));
  const list = (rows ?? []).filter(r => (!openOnly || r.status !== 'CLOSED') && (!q || [r.slip_no, r.customer_code, r.vehicle_no, r.gcs_in_no].join(' ').toLowerCase().includes(q.toLowerCase())));

  return <>
    {d && <Detail d={d} me={me} close={() => setD(null)} reload={() => show(d.slip.slip_no)} />}
    <div className="card">
      <h2>Return slips</h2>
      <div className="sub">Empty pallets coming back from customers · RS = AIS slip, RO = offline customer slip · click a slip for its lines</div>
      <div className="row" style={{ marginBottom: 12 }}>
        <label className="f">Find<input value={q} onChange={e => setQ(e.target.value)} placeholder="Slip, customer, vehicle, GCS-IN" style={{ minWidth: 260 }} /></label>
        <label className="small" style={{ display: 'flex', gap: 6, alignItems: 'center', paddingBottom: 8 }}><input type="checkbox" style={{ minWidth: 0 }} checked={openOnly} onChange={e => setOpenOnly(e.target.checked)} />Open only</label>
      </div>
      {err ? <div className="err">{err}</div> : !rows ? <div className="empty">Loading…</div> : <Table rows={list} rowKey={r => r.slip_no} onRow={r => show(r.slip_no)} empty="No slips match" cols={[
        ['Slip', r => <b>{r.slip_no}</b>], ['Plant', 'plant_code'], ['Customer', 'customer_code'], ['Mode', 'mode', 'B1 = AIS HHT at customer, B2 = customer document'], ['Vehicle', 'vehicle_no'],
        ['Declared', 'declared_qty'], ['Status', r => statusBadge(r.status)], ['GCS-IN', 'gcs_in_no'], ['Created', 'created_at'], ['Closed', 'closed_at']]}
        actions={r => <Btn onClick={() => openT(`/print/slip/${encodeURIComponent(r.slip_no)}`).catch(e => toast(e.message, true))}>🖨 Slip</Btn>} />}
    </div>
  </>;
}

function Detail({ d, me, close, reload }: { d: Json; me: Me; close: () => void; reload: () => void }) {
  const s = d.slip, doc = d.doc; const photos: string[] = JSON.parse(s.doc_photos || '[]');
  const [imgs, setImgs] = useState<string[]>([]);
  useEffect(() => {
    let alive = true; const urls: string[] = [];
    Promise.all(photos.map((_, i) => blobUrl(`/slips/${encodeURIComponent(s.slip_no)}/doc-photo/${i + 1}`).then(u => { urls.push(u); return u; }).catch(() => ''))).then(u => alive && setImgs(u.filter(Boolean)));
    return () => { alive = false; urls.forEach(URL.revokeObjectURL); };
  }, [s.slip_no, s.doc_photos]); // eslint-disable-line react-hooks/exhaustive-deps
  const recv = d.lines.filter((l: Json) => l.received).length;
  return <div className="card" style={{ marginBottom: 16, border: '2px solid #818cf8' }}>
    <h2>Slip {s.slip_no} {statusBadge(s.status)}<span style={{ flex: 1 }} /><Btn onClick={close}>Close</Btn></h2>
    <div className="sub">{s.customer_code} · {s.vehicle_no ?? 'no vehicle'} · declared {s.declared_qty ?? '-'} · received {recv} · created {fmt(s.created_at)}{s.gcs_in_no ? ' · GCS-IN ' + s.gcs_in_no : ''}</div>
    <Table rows={d.lines} empty="No lines" cols={[['Pallet', 'pallet_no'], ['Declared', r => r.declared ? '✓' : ''], ['Received', r => r.received ? '✓' : ''], ['Exception', r => r.exception ? statusBadge(r.exception) : ''], ['Resolved', r => r.resolved ? '✓' : '']]}
      actions={l => l.exception && !l.resolved && can(me, 'RECONCILE_CLOSE') ? <Btn onClick={() => api(`/slips/${encodeURIComponent(s.slip_no)}/resolve/${encodeURIComponent(l.pallet_no)}`, { method: 'POST' }).then(() => { toast('Resolved'); reload(); }).catch(e => toast(e.message, true))}>Resolve</Btn> : null} />
    {(doc || photos.length > 0) && <div style={{ marginTop: 14 }}>
      <h3 className="small muted" style={{ margin: '0 0 6px' }}>CUSTOMER DOCUMENT (PHOTO)</h3>
      {doc && <div className="small" style={{ display: 'grid', gap: 4 }}>
        <div>Pallet numbers read: <b>{doc.doc_qty ?? '-'}</b> · customer total <b>{doc.doc_total ?? '-'}</b> · count entered <b>{doc.declared_qty}</b> · received at yard <b>{doc.received}</b></div>
        {doc.by_type?.some((x: Json) => x.doc_qty != null) && <div><b>By type (received / document):</b> {doc.by_type.map((x: Json) => `${x.type} ${x.received}/${x.doc_qty ?? '-'}`).join(' · ')}</div>}
        {doc.on_doc_not_received?.length > 0 && <div className="err"><b>On the document, not received:</b> {doc.on_doc_not_received.join(', ')}</div>}
        {doc.received_not_on_doc?.length > 0 && <div style={{ color: '#b45309' }}><b>Received, not on the document:</b> {doc.received_not_on_doc.join(', ')}</div>}
        {doc.unread?.length > 0 && <div className="muted">Not recognised on the document: {doc.unread.join(', ')}</div>}
      </div>}
      <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', marginTop: 8 }}>{imgs.map(u => <a key={u} href={u} target="_blank" rel="noreferrer"><img src={u} alt="document" style={{ maxWidth: 240, maxHeight: 320, borderRadius: 8, border: '1px solid var(--line)' }} /></a>)}</div>
    </div>}
  </div>;
}
