// GCS · PDI match: open GCS (gate pass) pick lists with Bench trip, PDI result, loading progress and gate status. Developed by RYZ Systems
import { Fragment, useEffect, useState } from 'react';
import { api, Json, fmt } from '../api';
import type { Me, Nav } from '../App';
import { statusBadge } from './Pallets';
import { toast } from '../App';

const DONE = ['DISPATCHED', 'CANCELLED', 'LINKED'];

export default function Gcs({ me, nav }: { me: Me; nav: Nav }) {
  const [plants, setPlants] = useState<Json[]>([]);
  const [plant, setPlant] = useState(me.plant ?? '');
  const [rows, setRows] = useState<Json[] | null>(null); const [err, setErr] = useState('');
  const [match, setMatch] = useState<Record<string, Json>>({});
  const [open, setOpen] = useState<string | null>(null);
  const [showDone, setShowDone] = useState(false);

  useEffect(() => { if (!me.plant) api<Json[]>('/plants').then(setPlants).catch(() => {}); }, [me.plant]);
  useEffect(() => {
    const load = () => api<Json[]>(`/picklists${plant ? '?plant=' + plant : ''}`).then(r => {
      const g = r.filter(k => k.gcs_no && (showDone || !DONE.includes(k.status))).slice(0, 60);
      setRows(g); setErr('');
      g.forEach(k => api(`/picklists/${encodeURIComponent(k.picklist_no)}/pdi-match`).then(m => setMatch(x => ({ ...x, [k.picklist_no]: m }))).catch(e => setMatch(x => ({ ...x, [k.picklist_no]: { error: e.message } }))));
    }).catch(e => setErr(e.message));
    load(); const i = setInterval(load, 30000); return () => clearInterval(i);
  }, [plant, showDone]);

  return <div className="card">
    <h2>GCS inbox · PDI match <span className="b grey" title="Each GCS from the FTP inbox is matched card by card with the Dispatch Bench trip: PDI must be Accepted for every invoiced card before the vehicle can load. Click a row for the card list.">i</span></h2>
    <div className="sub">Open GCS pick lists · refreshes every 30 s · click a row to see every card</div>
    <div className="row" style={{ marginBottom: 12 }}>
      {!me.plant && <label className="f">Plant<select value={plant} onChange={e => setPlant(e.target.value)}><option value="">All plants</option>{plants.map(p => <option key={p.code} value={p.code}>{p.code} · {p.name}</option>)}</select></label>}
      <label className="small" style={{ display: 'flex', gap: 6, alignItems: 'center', paddingBottom: 8 }} title="Also show dispatched, cancelled and linked GCS">
        <input type="checkbox" style={{ minWidth: 0 }} checked={showDone} onChange={e => setShowDone(e.target.checked)} />Show finished</label>
    </div>
    {err ? <div className="err">{err}</div> : !rows ? <div className="empty">Loading…</div> : rows.length === 0 ? <div className="empty">No open GCS. New GCS files arrive from the FTP inbox by themselves.</div> :
      <div style={{ overflowX: 'auto' }}><table>
        <thead><tr><th>GCS</th><th>Vehicle</th><th>Customer</th><th title="Dispatch Bench trip matched to this GCS">Bench trip</th><th title="PDI result of the invoiced cards">PDI</th><th title="Cards loaded on the vehicle / all cards">Loading</th><th>Status</th><th></th></tr></thead>
        <tbody>{rows.map(k => { const m = match[k.picklist_no]; const st = pdi(m); const ld = loading(m);
          return <Fragment key={k.picklist_no}>
            <tr className="click" onClick={() => setOpen(open === k.picklist_no ? null : k.picklist_no)}>
              <td><b>{k.gcs_no}</b><div className="muted small">{k.picklist_no} · {fmt(k.created_at)}</div></td>
              <td>{k.vehicle_no}</td><td>{k.customer_code}<div className="muted small">{k.customer_name}</div></td>
              <td>{!m ? '…' : m.error ? '' : m.trip_no ? 'Trip ' + m.trip_no : <span className="b red" title="No Bench trip matches this GCS yet - link the vehicle">no trip</span>}</td>
              <td>{st}</td>
              <td>{ld && <div title={`${ld[0]} of ${ld[1]} cards loaded`} style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                <div style={{ width: 110, height: 7, borderRadius: 4, background: 'var(--line)', overflow: 'hidden' }}><div style={{ width: `${ld[1] ? 100 * ld[0] / ld[1] : 0}%`, height: '100%', background: 'var(--btn)' }} /></div><span className="small muted">{ld[0]}/{ld[1]}</span></div>}</td>
              <td>{statusBadge(k.status)}</td>
              <td style={{ whiteSpace: 'nowrap' }} onClick={e => e.stopPropagation()}>
                <button className="btn ghost" onClick={() => pdf(k.picklist_no, 'pdi-sheet')} title="PDI sheet PDF for the inspector">📋 PDI sheet</button>{' '}
                <button className="btn" onClick={() => pdf(k.picklist_no, 'gcs')} title="Gate pass (GCS) PDF">📄 GCS</button>
              </td>
            </tr>
            {open === k.picklist_no && m && <tr><td colSpan={8} style={{ background: 'var(--soft)' }}><Cards m={m} /></td></tr>}
          </Fragment>; })}</tbody>
      </table></div>}
    <div className="hint">Vehicle link, unlink, re-open and approvals stay in the classic console for now (user menu ▸ Open classic console). <a href="#/pallets" onClick={e => { e.preventDefault(); nav('pallets'); }}>Pallets</a></div>
  </div>;
}

function pdi(m: Json) {
  if (!m) return <span className="muted">…</span>;
  if (m.error) return <span className="b red" title={m.error}>error</span>;
  const c = m.counts ?? {}, total = (m.cards ?? []).length;
  if (m.ok) return <span className="b green">{c.ok}/{total} Accepted</span>;
  const parts = [c.hold && `${c.hold} Hold/Pending`, c.not_pdi && `${c.not_pdi} not PDI`, c.differs && `${c.differs} differ`, c.not_invoiced && `${c.not_invoiced} not invoiced`, c.removed && `${c.removed} removed`].filter(Boolean);
  const hard = !m.trip_no || c.differs || c.not_pdi;
  return <span className={'b ' + (hard ? 'red' : 'amber')} title={(m.issues ?? []).join('\n')}>{parts.join(' · ') || (hard ? 'HARD STOP' : 'waiting')}</span>;
}
const loading = (m: Json): [number, number] | null => m?.cards?.length ? [m.cards.filter((c: Json) => c.loaded).length, m.cards.length] : null;

function Cards({ m }: { m: Json }) {
  if (m.error) return <div className="err">{m.error}</div>;
  return <div style={{ padding: '6px 4px' }}>
    {(m.issues ?? []).length > 0 && <ul className="err small" style={{ margin: '0 0 8px' }}>{m.issues.map((x: string) => <li key={x}>{x}</li>)}</ul>}
    <table><thead><tr><th>LPN / card</th><th>Pallet</th><th>Invoice</th><th>GCS part · qty</th><th>Bench part · qty</th><th>PDI</th><th>Loaded</th></tr></thead>
      <tbody>{(m.cards ?? []).map((c: Json, i: number) => <tr key={i}>
        <td>{c.lpn_no}</td><td>{c.pallet}</td><td>{c.invoice}</td><td>{pq(c.gcs_part, c.gcs_qty)}</td><td>{pq(c.bench_part, c.bench_qty)}</td>
        <td>{statusBadge(c.status === 'OK' ? 'ACCEPTED' : c.status, c.pdi_reason ?? undefined)}</td><td>{c.loaded ? '✅' : ''}</td></tr>)}</tbody></table>
  </div>;
}

async function pdf(no: string, kind: 'gcs' | 'pdi-sheet') {
  try { const t = await api<Json>('/auth/ticket', { method: 'POST' }); window.open(`/api/v1/picklists/${encodeURIComponent(no)}/${kind}.pdf?tok=${encodeURIComponent(t.ticket)}`, '_blank'); }
  catch (e) { toast((e as Error).message, true); }
}

const pq = (p?: string | null, q?: number | null) => p || q ? `${p ?? '-'} · ${q ?? '-'}` : '–';
