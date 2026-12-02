// GCS · PDI match: open GCS (gate pass) pick lists with Bench trip, PDI result, loading progress and gate status. Developed by RYZ Systems
import { Fragment, useEffect, useState } from 'react';
import { api, Json, fmt, openT } from '../api';
import { can, type Me, type Nav } from '../App';
import { Table, Btn } from '../ui';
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
  const [reqs, setReqs] = useState<Json[]>([]); const [tick, setTick] = useState(0);
  const reload = () => setTick(t => t + 1);
  const one = (no: string) => api(`/picklists/${encodeURIComponent(no)}/pdi-match`).then(m => setMatch(x => ({ ...x, [no]: m }))).catch(e => setMatch(x => ({ ...x, [no]: { error: e.message } })));
  useEffect(() => { api<Json[]>('/link-requests?status=').then(setReqs).catch(() => setReqs([])); }, [tick]);
  useEffect(() => { if (!open) return; const i = setInterval(() => { if (!document.hidden) one(open); }, 15000); return () => clearInterval(i); }, [open]);   // open card list is live
  const canRm = can(me, 'PICKLIST_CREATE', 'EMPTY_RETURN', 'INTEGRATION_CONFIG'), canAp = can(me, 'GCS_LINK_APPROVE');
  const decide = (x: Json, a: 'approve' | 'reject') => { const note = a === 'reject' ? (prompt('Reason for rejecting') ?? '') : ''; api(`/link-requests/${x.id}/${a}`, { method: 'POST', body: { note } }).then(() => { toast('Request ' + a + 'd'); reload(); }).catch(e => toast(e.message, true)); };

  useEffect(() => { if (!me.plant) api<Json[]>('/plants').then(setPlants).catch(() => {}); }, [me.plant]);
  useEffect(() => {
    const load = () => api<Json[]>(`/picklists${plant ? '?plant=' + plant : ''}`).then(r => {
      const g = r.filter(k => k.gcs_no && (showDone || !DONE.includes(k.status))).slice(0, 60);
      setRows(g); setErr('');
      g.forEach(k => one(k.picklist_no));
    }).catch(e => setErr(e.message));
    load(); const i = setInterval(load, 30000); return () => clearInterval(i);
  }, [plant, showDone, tick]); // eslint-disable-line react-hooks/exhaustive-deps

  return <>
    {reqs.length > 0 && <div className="card" style={{ marginBottom: 16 }}>
      <h2>GCS ↔ Bench trip link requests</h2>
      <div className="sub">A GCS whose part cards do not prove its Bench trip is linked only when a supervisor asks and an admin approves (not the same person).</div>
      <Table rows={reqs} cols={[['GCS', 'gcs_no'], ['Vehicle (GCS / trip)', x => `${x.gcs_vehicle || '-'} / ${x.trip_vehicle || '-'}`], ['Bench trip', x => x.trip_no + (x.bench_ref ? ` (${x.bench_ref})` : '')], ['Reason', 'reason'], ['Asked by', x => `${x.requested_by} · ${fmt(x.requested_at)}`], ['Status', x => statusBadge(x.status)], ['Decision', x => x.decided_by ? `${x.decided_by} · ${fmt(x.decided_at)}${x.decision_note ? ' · ' + x.decision_note : ''}` : '']]}
        actions={x => x.status === 'PENDING' && canAp && x.requested_by !== me.user_id ? <div className="acts"><Btn primary onClick={() => decide(x, 'approve')}>Approve</Btn><Btn danger onClick={() => decide(x, 'reject')}>Reject</Btn></div> : null} />
    </div>}
    <div className="card">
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
                <button className="btn" onClick={() => pdf(k.picklist_no, 'gcs')} title="Gate pass (GCS) PDF">📄 GCS</button>{' '}
                {k.status === 'OPEN' && canRm && <Btn danger onClick={() => { if (confirm(`Remove GCS ${k.gcs_no} (${k.vehicle_no || 'no vehicle'}) from the queue?\nPallets already scanned onto it are released. The GCS comes back only if its file is dropped again.`)) api(`/picklists/${k.picklist_no}/cancel`, { method: 'POST' }).then(() => { toast(`GCS ${k.gcs_no} removed from the queue`); reload(); }).catch(e => toast(e.message, true)); }}>Remove</Btn>}
                {k.status === 'CANCELLED' && canAp && <Btn danger title="Only when the GCS is NOT cancelled in the ERP: opens it again (nothing may be loaded)" onClick={() => { if (confirm(`GCS ${k.gcs_no} is NOT cancelled in the ERP - open it again?`)) api<Json>(`/picklists/${k.picklist_no}/reopen`, { method: 'POST' }).then(r => { toast('Reopened' + (r.linked_to ? ' - linked to Bench trip ' + r.linked_to : '')); reload(); }).catch(e => toast(e.message, true)); }}>↺ Reopen</Btn>}
              </td>
            </tr>
            {open === k.picklist_no && m && <tr><td colSpan={8} style={{ background: 'var(--soft)', whiteSpace: 'normal' }}><Cards m={m} no={k.picklist_no} me={me} refresh={() => one(k.picklist_no)} reload={reload} /></td></tr>}
          </Fragment>; })}</tbody>
      </table></div>}
    <div className="hint">An open card list refreshes every 15 s. GCS without a Bench trip: open it and use "Request link" (an admin approves). FTP settings: <a href="#/gcsset" onClick={e => { e.preventDefault(); nav('gcsset'); }}>Admin › GCS inbox settings</a></div>
  </div>
  </>;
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

const LAB: Record<string, string> = { OK: '✔ match', NOT_PDI: '⛔ not on Bench PDI check sheet', REMOVED: '⛔ removed by Bench (PDI reject / alternate)', HOLD: '⏸ PDI HOLD (rework) - not to load', PENDING: '⏳ PDI not done yet - not to load',
  PLANNED: '⏳ not picked yet - not to load', HOLD_OUT: '⏸ not PDI Accepted, not invoiced (stays back)', NOT_INVOICED: '⚠ PDI done, not invoiced', DIFFERS: '⚠ item / qty differs', NO_TRIP: '⛔ no Bench trip' };
const cardLabel = (c: Json) => c.status === 'REMOVED' && c.pdi_status === 'REJECT' ? '⛔ rejected at PDI' : c.status === 'REMOVED' && c.pdi_status === 'PLANNED' ? '⛔ dropped from the trip (not picked)'
  : c.status === 'HOLD_OUT' && c.pdi_status === 'PLANNED' ? '⏳ not picked yet, not invoiced' : LAB[c.status] ?? c.status;
const cardColor = (s: string) => s === 'OK' ? 'green' : ['NOT_PDI', 'REMOVED', 'NO_TRIP'].includes(s) ? 'red' : 'amber';

function Cards({ m, no, me, refresh, reload }: { m: Json; no: string; me: Me; refresh: () => void; reload: () => void }) {
  const [cands, setCands] = useState<Json[] | null>(null); const [trip, setTrip] = useState(''); const [reason, setReason] = useState('');
  const canAsk = !m.trip_no && ((me as Json).supervisor || can(me, 'GCS_LINK_REQUEST'));
  useEffect(() => { if (canAsk) api<Json[]>(`/picklists/${encodeURIComponent(no)}/trip-candidates`).then(c => { setCands(c); setTrip(c[0]?.trip_no ?? ''); }).catch(() => setCands([])); }, [no, canAsk]);
  if (m.error) return <div className="err">{m.error}</div>;
  const n = m.counts ?? {};
  const K = ({ v, t, c }: { v: number; t: string; c: string }) => <div className="kpi" style={{ ['--c' as string]: c, padding: '8px 12px' }}><div className="v" style={{ fontSize: 22 }}>{v ?? 0}</div><div className="l">{t}</div></div>;
  return <div style={{ padding: '6px 4px' }}>
    <div style={{ marginBottom: 8 }}><b>GCS {m.gcs_no || no} ↔ {m.trip_no ? `Bench trip ${m.trip_no}${m.bench_ref ? ` (${m.bench_ref})` : ''}` : 'no Bench trip'}</b> {statusBadge(m.trip_no ? (m.link_mode === 'ADMIN' ? 'APPROVED' : 'OK') : 'NO_TRIP')}
      <div className="muted small">{[`Vehicle ${m.vehicle_no || '-'}`, `Customer ${m.customer_code || '-'}`, m.invoices?.length ? `${m.invoices.length} invoice(s): ${m.invoices.join(', ')}` : '', m.pdi_sign ? 'PDI by ' + m.pdi_sign : '', m.link_mode === 'ADMIN' ? 'linked by approved request (item totals checked)' : m.trip_no ? 'linked by part cards' : ''].filter(Boolean).join(' · ')}</div></div>
    <div className="kpis" style={{ gridTemplateColumns: 'repeat(auto-fit, minmax(150px, 1fr))', marginBottom: 10 }}>
      <K v={n.ok} t="In GCS + PDI OK" c="#16a34a" /><K v={(n.not_pdi ?? 0) + (n.removed ?? 0)} t="Not PDI OK / removed" c="#dc2626" /><K v={n.not_invoiced} t="PDI OK, not in GCS" c="#d97706" />
      <K v={n.differs} t="Item / qty differs" c="#d97706" /><K v={n.hold} t="Invoiced, not Accepted" c="#d97706" /><K v={(m.cards ?? []).filter((c: Json) => c.loaded).length} t="Loaded" c="#94a3b8" />
    </div>
    {m.ok ? <div style={{ background: '#dcfce7', color: '#166534', padding: '8px 12px', borderRadius: 8, fontWeight: 600, marginBottom: 8 }}>✔ Bench PDI check sheet and GCS agree - challan and QR gate pass are made when loading is finished.</div>
      : <div style={{ background: '#fee2e2', color: '#991b1b', padding: '8px 12px', borderRadius: 8, fontWeight: 600, marginBottom: 8 }}>⛔ No challan, no QR gate pass: {(m.issues ?? []).join(' · ')}</div>}
    <Table rows={m.cards ?? []} empty="No cards" cols={[['Part card', c => c.lpn_no || (c.item_level ? '(item total)' : '')], ['Pallet', 'pallet'], ['Invoice', c => c.invoice || (c.status === 'NOT_INVOICED' ? '– not in GCS –' : '')], ['Item (GCS / Bench)', c => `${c.gcs_part || '–'} / ${c.bench_part || '–'}`],
      ['Qty (GCS / Bench)', c => `${c.gcs_qty ?? '–'} / ${c.bench_qty ?? '–'}`], ['Check', c => <><span className={'b ' + cardColor(c.status)}>{cardLabel(c)}</span>{c.pdi_reason && <div className="muted small">{c.pdi_reason}</div>}</>], ['Removed', c => fmt(c.removed_at)], ['Loaded', c => c.loaded ? '✅' : '']]} />
    <div className="row" style={{ marginTop: 10 }}>
      <Btn title="Match again now with the latest Bench and GCS data" onClick={() => api<Json>(`/picklists/${no}/pdi-relink`, { method: 'POST' }).then(x => { toast(x.linked_to ? 'Linked to ' + x.linked_to : 'No single Bench trip carries every GCS card'); refresh(); }).catch(e => toast(e.message, true))}>↻ Refresh match</Btn>
      {m.trip_no && can(me, 'GCS_LINK_APPROVE') && <Btn danger title="Undo a wrong link - only while nothing is loaded and no challan exists" onClick={() => { if (confirm(`Unlink this GCS from Bench trip ${m.trip_no}? Only possible while nothing is loaded.`)) api(`/picklists/${no}/unlink`, { method: 'POST' }).then(() => { toast('Unlinked'); refresh(); }).catch(e => toast(e.message, true)); }}>Unlink (admin)</Btn>}
      {canAsk && <>
        <label className="f">Bench trip<select value={trip} onChange={e => setTrip(e.target.value)} style={{ minWidth: 260 }}>{!cands?.length && <option value="">– no open Bench trip –</option>}{(cands ?? []).map(c => <option key={c.trip_no} value={c.trip_no}>{c.trip_no}{c.bench_ref ? ` (${c.bench_ref})` : ''} · {c.vehicle_no || '-'}{c.same_vehicle ? ' ✓ same vehicle' : ''} · {c.cards} cards / {c.qty} pcs</option>)}</select></label>
        <label className="f">Reason<input value={reason} onChange={e => setReason(e.target.value)} placeholder="Why the cards cannot prove the trip" style={{ minWidth: 260 }} /></label>
        <button className="btn" disabled={!trip || !reason} title="Use only when the GCS has no part cards. An admin (not you) must approve before loading can start." onClick={() => api(`/picklists/${no}/link-request`, { method: 'POST', body: { trip_no: trip, reason } }).then(() => { toast('Link request sent to the admin'); reload(); }).catch(e => toast(e.message, true))}>Request link (admin approves)</button>
      </>}
    </div>
    {(m.requests ?? []).length > 0 && <div className="muted small" style={{ marginTop: 8 }}>Link requests: {m.requests.map((q: Json) => `${q.trip_no} ${q.status} (${q.requested_by}${q.decided_by ? ' → ' + q.decided_by : ''})`).join(' · ')}</div>}
  </div>;
}

const pdf = (no: string, kind: 'gcs' | 'pdi-sheet') => openT(`/api/v1/picklists/${encodeURIComponent(no)}/${kind}.pdf`).catch(e => toast(e.message, true));

