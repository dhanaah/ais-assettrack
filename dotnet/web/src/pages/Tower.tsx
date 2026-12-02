// Plant control tower: one card per plant - pallets in plant, at customers, over limit, return rate (last 4 weeks). Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json, n } from '../api';
import type { Me, Nav } from '../App';

export default function Tower({ me, nav }: { me: Me; nav: Nav }) {
  const [cards, setCards] = useState<Json[] | null>(null); const [err, setErr] = useState('');
  useEffect(() => {
    const load = async () => {
      try {
        const plants: Json[] = me.plant ? [{ code: me.plant, name: me.plant }] : (await api<Json[]>('/plants')).filter(p => p.active !== false);
        const out = await Promise.all(plants.map(async p => {
          const d = await api(`/dashboard?plant=${p.code}&weeks=4`).catch(() => null);
          if (!d) return { ...p, err: true };
          const disp = d.trend.reduce((s: number, x: Json) => s + x.dispatched, 0), ret = d.trend.reduce((s: number, x: Json) => s + x.returned, 0);
          return { ...p, k: d.kpis, rate: disp ? Math.min(100, Math.round(100 * ret / disp)) : null, disp, ret };
        }));
        setCards(out); setErr('');
      } catch (e) { setErr((e as Error).message); }
    };
    load(); const i = setInterval(load, 120000); return () => clearInterval(i);
  }, [me.plant]);

  return <div className="card">
    <h2>Plant control tower</h2>
    <div className="sub">All plants on one server · return rate = pallets returned ÷ dispatched in the last 4 weeks · refreshes every 2 minutes</div>
    {err ? <div className="err">{err}</div> : !cards ? <div className="empty">Loading…</div> : cards.length === 0 ? <div className="empty">No plants set up yet</div> :
      <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(300px, 1fr))', gap: 14 }}>
        {cards.map(c => <div key={c.code} className="card" style={{ padding: 16, cursor: 'pointer' }} onClick={() => nav('dash')} title="Open the dashboard">
          <div style={{ display: 'flex', alignItems: 'flex-start', gap: 10 }}>
            <div style={{ flex: 1 }}><b style={{ fontSize: 15.5 }}>{c.code} {c.name !== c.code ? c.name.replace(new RegExp('^' + c.code + '\\s*'), '') : ''}</b>
              <div className="muted small">{c.err ? 'not reachable' : `${n(c.k.total)} pallets`}</div></div>
            {!c.err && <Ring v={c.rate} />}
          </div>
          {!c.err && <table style={{ marginTop: 8 }}><tbody>
            <Line l="In plant" v={n(c.k.home)} h="At their home plant" />
            <Line l="At customers" v={n(c.k.at_customer)} />
            <Line l="Over limit" v={n(c.k.overdue)} red={c.k.overdue > 0} h="Past the customer's holding days" />
            <Line l="In transit / other plants" v={`${n(c.k.in_transit)} / ${n(c.k.away_plants)}`} />
            <Line l="Return rate (4 weeks)" v={c.rate === null ? '-' : `${c.rate}%`} h={`${c.ret} returned of ${c.disp} dispatched`} />
          </tbody></table>}
        </div>)}
      </div>}
  </div>;
}

const Line = ({ l, v, red, h }: { l: string; v: string; red?: boolean; h?: string }) =>
  <tr title={h}><td style={{ padding: '4px 0', border: 0 }}>{l}</td><td className="num" style={{ padding: '4px 0', border: 0, fontWeight: 700, color: red ? 'var(--red)' : undefined }}>{v}</td></tr>;

function Ring({ v }: { v: number | null }) {
  const r = 24, c = 2 * Math.PI * r, f = (v ?? 0) / 100, col = v === null ? '#94a3b8' : v >= 90 ? '#10b981' : v >= 75 ? '#f59e0b' : '#dc2626';
  return <svg width="62" height="62" viewBox="0 0 62 62" aria-label={v === null ? 'no dispatches' : v + '% returned'}>
    <circle cx="31" cy="31" r={r} fill="none" stroke="var(--line)" strokeWidth="7" />
    <circle cx="31" cy="31" r={r} fill="none" stroke={col} strokeWidth="7" strokeLinecap="round" strokeDasharray={`${f * c} ${c}`} transform="rotate(-90 31 31)" />
    <text x="31" y="36" textAnchor="middle" fontSize="14" fontWeight="800" fill="var(--ink)">{v === null ? '-' : v + '%'}</text>
  </svg>;
}
