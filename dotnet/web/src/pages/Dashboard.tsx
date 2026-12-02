// Dashboard: KPI tiles, dispatched vs returned per week, live activity, customer holding, plant position. Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json, n, time, fmt } from '../api';
import type { Me, Nav } from '../App';
import { statusBadge } from './Pallets';

export default function Dashboard({ me, nav }: { me: Me; nav: Nav }) {
  const [plants, setPlants] = useState<Json[]>([]);
  const [plant, setPlant] = useState(me.plant ?? '');
  const [weeks, setWeeks] = useState(8);
  const [d, setD] = useState<Json>(null); const [err, setErr] = useState('');
  const [live, setLive] = useState<Json[]>([]);

  useEffect(() => { if (!me.plant) api<Json[]>('/plants').then(setPlants).catch(() => {}); }, [me.plant]);
  useEffect(() => {
    const load = () => api(`/dashboard?weeks=${weeks}${plant ? '&plant=' + plant : ''}`).then(x => { setD(x); setErr(''); }).catch(e => setErr(e.message));
    load(); const i = setInterval(load, 60000); return () => clearInterval(i);
  }, [plant, weeks]);
  useEffect(() => {
    const load = () => api<Json[]>(`/reports/live?limit=8${plant ? '&plant=' + plant : ''}`).then(setLive).catch(() => {});
    load(); const i = setInterval(load, 15000); return () => clearInterval(i);
  }, [plant]);

  if (err) return <div className="card err">{err}</div>;
  if (!d) return <div className="empty">Loading dashboard…</div>;
  const k = d.kpis, tr: Json[] = d.trend ?? [];
  const disp = tr.map(x => x.dispatched as number), ret = tr.map(x => x.returned as number);
  const wk = (a: number[]) => a.length >= 2 ? a[a.length - 1] - a[a.length - 2] : null;

  return <>
    <div className="row" style={{ marginBottom: 14 }}>
      {!me.plant && <label className="f" title="Central users see all plants; pick one to narrow every tile and chart">Plant
        <select value={plant} onChange={e => setPlant(e.target.value)}><option value="">All plants</option>{plants.map(p => <option key={p.code} value={p.code}>{p.code} · {p.name}</option>)}</select></label>}
      <label className="f" title="How many weeks the dispatch / return chart covers">Trend window
        <select value={weeks} onChange={e => setWeeks(+e.target.value)}>{[4, 8, 12, 26].map(w => <option key={w} value={w}>{w} weeks</option>)}</select></label>
      <div className="sp" style={{ flex: 1 }} />
      <span className="muted small">Updated {time(d.as_of)} · refreshes every minute</span>
    </div>

    <div className="kpis">
      <Kpi l="Pallets" v={k.total} c="var(--blue)" d={`${n(k.home)} at home plant`} spark={disp} click={() => nav('pallets')} hint="All active pallets (discontinued not counted)" />
      <Kpi l="At customers" v={k.at_customer} c="var(--violet)" d={delta(wk(disp), 'dispatched')} spark={disp} hint="At or returning from customers" click={() => nav('pallets', 'AT_CUSTOMER')} />
      <Kpi l="Over holding days" v={k.overdue} c="var(--red)" d="past the customer's holding limit" hint="Customer holding limit, else the plant default" warn={k.overdue > 0} />
      <Kpi l="In transit" v={k.in_transit} c="var(--green)" d={`${n(k.away_plants)} at other plants`} hint="Between AIS plants" />
      <Kpi l="Open pick lists" v={k.open_picklists} c="var(--amber)" d={`${n(k.open_slips)} open return slips`} hint="Pick lists not yet dispatched or cancelled" />
      <Kpi l="Returned (week)" v={ret[ret.length - 1] ?? 0} c="var(--orange)" d={delta(wk(ret), 'returned')} spark={ret} hint="Pallets back home this week" />
    </div>

    <div className="grid g2">
      <div className="card">
        <h2>Dispatch vs return · last {weeks} weeks</h2>
        <div className="sub">Pallets out to customers and back home, per week</div>
        <Bars labels={tr.map(x => String(x.week))} a={disp} b={ret} />
        <div className="small" style={{ display: 'flex', gap: 16, marginTop: 6 }}><span><i className="sw" style={sw('#2563eb')} />Dispatched</span><span><i style={sw('#ef4444')} />Returned</span></div>
      </div>
      <div className="card">
        <h2>Live activity</h2>
        <div className="sub">Latest pallet movements · refreshes every 15 s</div>
        {live.length === 0 ? <div className="empty">No movements yet</div> : <ul className="live">
          {live.map(r => <li key={r.id} className="click" style={{ cursor: 'pointer' }} onClick={() => nav('timeline', r.pallet_no)} title="Open this pallet's timeline">
            <span className="t">{time(r.ts)}</span>{statusBadge(r.to ?? r.event, r.event)}
            <span className="x">{r.pallet_no}{r.customer ? ' · ' + r.customer : ''}{r.ref ? ' · ' + r.ref : ''}{r.user ? ' · ' + r.user : ''}</span>
          </li>)}
        </ul>}
      </div>
    </div>

    <div className="grid g2e" style={{ marginTop: 16 }}>
      <div className="card">
        <h2>Customer holding</h2>
        <div className="sub">Top 12 by overdue, then quantity · days since dispatch</div>
        {(d.holding ?? []).length === 0 ? <div className="empty">No pallets at customers</div> : <table>
          <thead><tr><th>Customer</th><th className="num">Pallets</th><th className="num">0-30 d</th><th className="num">31-60 d</th><th className="num">61+ d</th><th className="num" title="Days over the holding limit">Overdue</th><th className="num">Limit</th></tr></thead>
          <tbody>{d.holding.map((h: Json) => <tr key={h.plant + h.customer}><td><b>{h.name}</b> <span className="muted small">{h.plant}</span></td>
            <td className="num">{h.qty}</td><td className="num">{h.b0_30}</td><td className="num">{h.b31_60}</td><td className="num">{h.b61}</td>
            <td className="num">{h.overdue ? <span className="b red">{h.overdue}</span> : 0}</td><td className="num muted">{h.limit} d</td></tr>)}</tbody>
        </table>}
      </div>
      <div className="card">
        <h2>Where are the pallets</h2>
        <div className="sub">By home plant</div>
        {(d.position ?? []).length === 0 ? <div className="empty">No pallets yet</div> : <table>
          <thead><tr><th>Plant</th><th className="num">At home</th><th className="num">At customers</th><th className="num">Other plants</th><th className="num">In transit</th><th className="num">Damaged</th></tr></thead>
          <tbody>{d.position.map((p: Json) => <tr key={p.plant}><td><b>{p.plant}</b></td><td className="num">{p.home}</td><td className="num">{p.at_customer}</td><td className="num">{p.other_plant}</td><td className="num">{p.in_transit}</td><td className="num">{p.damaged}</td></tr>)}</tbody>
        </table>}
        <div className="hint">Generated {fmt(d.as_of)}</div>
      </div>
    </div>
  </>;
}

const sw = (c: string): React.CSSProperties => ({ display: 'inline-block', width: 10, height: 10, borderRadius: 2, background: c, marginRight: 6 });
const delta = (v: number | null, what: string) => v === null ? '' : v === 0 ? `same ${what} as last week` : `${v > 0 ? '+' : ''}${v} ${what} vs last week`;

function Kpi({ l, v, c, d, spark, hint, click, warn }: { l: string; v: number; c: string; d?: string; spark?: number[]; hint?: string; click?: () => void; warn?: boolean }) {
  return <div className="kpi" style={{ ['--c' as string]: c, cursor: click ? 'pointer' : 'default' }} title={hint} onClick={click}>
    <div className="l">{l}</div><div className="v" style={warn ? { color: 'var(--red)' } : undefined}>{n(v)}</div><div className={'d' + (d?.startsWith('+') ? ' up' : d?.startsWith('-') ? ' dn' : '')}>{d}</div>
    {spark && spark.length > 1 && <Spark v={spark} c={c} />}
  </div>;
}

function Spark({ v, c }: { v: number[]; c: string }) {
  const w = 60, h = 18, mx = Math.max(1, ...v), st = w / (v.length - 1);
  return <svg width={w} height={h} aria-hidden><polyline fill="none" stroke={c} strokeWidth="1.6" points={v.map((x, i) => `${i * st},${h - 2 - (x / mx) * (h - 4)}`).join(' ')} /></svg>;
}

function Bars({ labels, a, b }: { labels: string[]; a: number[]; b: number[] }) {
  const W = 800, H = 190, mx = Math.max(1, ...a, ...b), gw = W / Math.max(1, labels.length), bw = Math.min(42, gw / 2 - 6);
  return <svg viewBox={`0 0 ${W} ${H + 22}`} style={{ width: '100%', height: 'auto' }} role="img" aria-label="Dispatched and returned per week">
    <defs>
      <linearGradient id="ga" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stopColor="#2f7be0" /><stop offset="1" stopColor="#1e3a8a" /></linearGradient>
      <linearGradient id="gb" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stopColor="#f87171" /><stop offset="1" stopColor="#dc2626" /></linearGradient>
    </defs>
    {labels.map((l, i) => { const x = i * gw + gw / 2, ha = (a[i] / mx) * (H - 14), hb = (b[i] / mx) * (H - 14);
      return <g key={l + i}>
        <rect x={x - bw - 2} y={H - ha} width={bw} height={ha} rx="4" fill="url(#ga)"><title>{l}: {a[i]} dispatched</title></rect>
        <rect x={x + 2} y={H - hb} width={bw} height={hb} rx="4" fill="url(#gb)"><title>{l}: {b[i]} returned</title></rect>
        <text x={x} y={H + 16} textAnchor="middle" fontSize="12" fill="var(--muted)">{l.length > 7 ? l.slice(-5) : l}</text>
      </g>; })}
    <line x1="0" x2={W} y1={H} y2={H} stroke="var(--line)" />
  </svg>;
}
