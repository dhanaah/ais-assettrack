// Pallet timeline: every movement newest first, plus holding days at the customer. Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json, fmt, daysSince } from '../api';
import { toast } from '../App';
import type { Nav } from '../App';
import { statusBadge } from './Pallets';

const DOT: Record<string, string> = { AT_CUSTOMER: '#6d4ee8', IN_RETURN: '#8b5cf6', IN_TRANSIT: '#f59e0b', AVAILABLE: '#10b981', RETURNED: '#10b981', DAMAGED: '#dc2626', UNDER_REPAIR: '#f59e0b', DISCONTINUED: '#94a3b8' };

export default function Timeline({ palletNo, nav }: { palletNo?: string; nav: Nav }) {
  const [q, setQ] = useState(palletNo ?? '');
  const [d, setD] = useState<Json>(null); const [err, setErr] = useState(''); const [limit, setLimit] = useState<number | null>(null);

  useEffect(() => {
    setQ(palletNo ?? ''); setD(null); setErr(''); setLimit(null);
    if (!palletNo) return;
    api(`/pallets/${encodeURIComponent(palletNo)}`).then(async r => {
      setD(r);
      const p = r.pallet;
      if (p.status === 'AT_CUSTOMER' || p.status === 'IN_RETURN') {
        const [cs, ps] = await Promise.all([api<Json[]>(`/customers?plant=${p.home_plant}`).catch(() => []), api<Json[]>('/plants').catch(() => [])]);
        const c = cs.find(x => x.code === p.customer_code);
        setLimit(c?.holding_limit_days > 0 ? c.holding_limit_days : ps.find(x => x.code === p.home_plant)?.holding_days_default ?? 30);
      }
    }).catch(e => setErr(e.message));
  }, [palletNo]);

  const p = d?.pallet, hist: Json[] = d?.history ?? [];
  const atCust = p && (p.status === 'AT_CUSTOMER' || p.status === 'IN_RETURN');
  const days = atCust ? daysSince(p.dispatch_date) : 0;

  return <>
    <div className="card" style={{ marginBottom: 16 }}>
      <form className="row" onSubmit={e => { e.preventDefault(); if (q.trim()) nav('timeline', q.trim()); }}>
        <label className="f" title="Full pallet number, or the tag number scanned on the HHT">Pallet number or tag<input value={q} onChange={e => setQ(e.target.value)} placeholder="e.g. AIS-AAC-RW-0004231" style={{ minWidth: 280 }} autoFocus={!palletNo} /></label>
        <button className="btn">Show timeline</button>
        <span className="muted small">Tip: Ctrl K finds a pallet from anywhere.</span>
      </form>
    </div>
    {err && <div className="card err">{err}</div>}
    {!palletNo ? null : !d ? (!err && <div className="empty">Loading…</div>) : <div className="grid g2">
      <div className="card">
        <h2>Pallet {p.pallet_no} {statusBadge(p.status)}{atCust && <span className="b violet">{days} days</span>}
          {p.card_no && <span className={'b ' + (p.reg_state === 'TAGGED' ? 'green' : p.reg_state === 'PENDING' ? 'amber' : 'grey')} title="Pallet first seen by the number on its pallet card">
            card {p.card_no} · {p.reg_state === 'TAGGED' ? 'QR locked' : p.reg_state === 'PENDING' ? 'waiting' : p.reg_state === 'CARD' ? 'no QR yet' : p.reg_state}</span>}
          <span style={{ flex: 1 }} />
          {p.card_no && p.current_tag && <button className="btn ghost" style={{ color: 'var(--red)' }} title="Admin only: remove the QR from this card pallet (e.g. label damaged / on the wrong pallet). Logged with the reason."
            onClick={() => { const reason = prompt(`Unbind QR ${p.current_tag} from card pallet ${p.card_no}? Reason (logged):`); if (!reason) return;
              api(`/pallets/${encodeURIComponent(p.pallet_no)}/unbind`, { method: 'POST', body: { reason } }).then(() => api(`/pallets/${encodeURIComponent(p.pallet_no)}`)).then(r => { toast('QR unbound'); setD(r); }).catch(e => toast(e.message, true)); }}>Unbind QR</button>}</h2>
        <div className="sub">Type {p.pallet_type ?? '-'} · home {p.home_plant}{p.location_plant && p.location_plant !== p.home_plant ? ' · now at ' + p.location_plant : ''}{p.current_tag ? ' · tag ' + p.current_tag : ''} · {p.load_state ?? ''} · zone {p.zone ?? '-'} · every movement, newest first</div>
        {d.other_plant ? <div className="empty">This pallet belongs to another plant - its history is shown only to that plant and central users.</div>
          : hist.length === 0 ? <div className="empty">No movements recorded yet</div>
          : <ul className="tl">{hist.map(h => <li key={h.id} style={{ ['--c' as string]: DOT[h.to_status] ?? '#2563eb' }}>
            <div className="h">{title(h)}</div>
            <div className="m">{fmt(h.ts)}{h.user_id ? ' · ' + h.user_id : ''}{h.device_id ? ' · ' + h.device_id : ''}{h.ref_doc ? ' · ' + h.ref_doc : ''}{h.plant_code ? ' · ' + h.plant_code : ''}{h.remarks ? ' · ' + h.remarks : ''}</div>
          </li>)}</ul>}
        {hist.length >= 200 && <div className="hint">Showing the latest 200 movements.</div>}
      </div>
      <div className="card">
        <h2>Holding</h2>
        {atCust && limit ? <>
          <div className="sub">At {p.customer_code} · limit {limit} days{p.challan_ref ? ' · challan ' + p.challan_ref : ''}</div>
          <Donut days={days} limit={limit} />
          <div className="muted" style={{ textAlign: 'center' }}>{days > limit ? <b className="err">{days - limit} days over the limit</b> : `${limit - days} days left`} · dispatched {fmt(p.dispatch_date, true).slice(0, 9)}</div>
        </> : <div className="sub">Not at a customer now. Holding days count from dispatch while the pallet is at a customer.</div>}
        <table style={{ marginTop: 14 }}><tbody>
          {([['Pick list', p.picklist_no], ['Load ref', p.load_ref], ['Purchase date', fmt(p.purchase_date).slice(0, 9)], ['Tare kg', p.tare_kg], ['Size', p.size], ['Notes', p.notes], ['Updated', fmt(p.updated_at)]] as [string, unknown][])
            .filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => <tr key={k}><td className="muted">{k}</td><td>{String(v)}</td></tr>)}
        </tbody></table>
      </div>
    </div>}
  </>;
}

function title(h: Json) {
  const ev = String(h.event_type ?? '').replace(/_/g, ' ');
  const mv = h.from_status && h.to_status && h.from_status !== h.to_status ? `${h.from_status.replace(/_/g, ' ')} → ${h.to_status.replace(/_/g, ' ')}` : '';
  return <>{ev}{mv && <span className="muted" style={{ fontWeight: 400 }}> · {mv}</span>}{h.customer_code ? <span style={{ fontWeight: 400 }}> · {h.customer_code}</span> : null}</>;
}

function Donut({ days, limit }: { days: number; limit: number }) {
  const r = 70, c = 2 * Math.PI * r, f = Math.min(1, days / limit);
  return <svg viewBox="0 0 200 180" style={{ width: '100%', maxHeight: 200 }} role="img" aria-label={`${days} of ${limit} days`}>
    <defs><linearGradient id="dg" x1="0" y1="1" x2="1" y2="0"><stop offset="0" stopColor="#1e3a8a" /><stop offset="1" stopColor="#dc2626" /></linearGradient></defs>
    <circle cx="100" cy="90" r={r} fill="none" stroke="var(--line)" strokeWidth="16" />
    <circle cx="100" cy="90" r={r} fill="none" stroke={days > limit ? '#dc2626' : 'url(#dg)'} strokeWidth="16" strokeLinecap="round" strokeDasharray={`${f * c} ${c}`} transform="rotate(-90 100 90)" />
    <text x="100" y="102" textAnchor="middle" fontSize="38" fontWeight="800" fill="var(--ink)">{days}d</text>
  </svg>;
}
