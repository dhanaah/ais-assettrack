// Ctrl K: find a pallet (number or tag) and open its timeline; also jump to pages. Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json } from './api';
import type { Nav } from './App';
import { statusBadge } from './pages/Pallets';

const PAGES: [string, string][] = [['dash', 'Dashboard'], ['gcs', 'GCS inbox · PDI match'], ['picklists', 'Pick lists'], ['pdi', 'PDI status'], ['stock', 'WMS stock & LPN'], ['slips', 'Return slips'], ['pallets', 'Pallets'], ['timeline', 'Pallet timeline'], ['tower', 'Plant control tower'], ['users', 'Users']];

export default function Search({ nav, close }: { nav: Nav; close: () => void }) {
  const [q, setQ] = useState(''); const [rows, setRows] = useState<Json[]>([]); const [sel, setSel] = useState(0);
  useEffect(() => {
    if (q.trim().length < 3) { setRows([]); return; }
    const t = setTimeout(() => api<Json>(`/pallets?q=${encodeURIComponent(q.trim())}&limit=8`).then(r => { setRows(r.items); setSel(0); }).catch(() => setRows([])), 220);
    return () => clearTimeout(t);
  }, [q]);
  const pages = PAGES.filter(([, l]) => q && l.toLowerCase().includes(q.toLowerCase()));
  const items: [string, () => void, React.ReactNode][] = [
    ...rows.map(r => [r.pallet_no, () => nav('timeline', r.pallet_no), <>{statusBadge(r.status)} <b>{r.pallet_no}</b> <span className="muted small">{r.current_tag ? 'tag ' + r.current_tag + ' · ' : ''}{r.location_plant ?? r.home_plant}{r.customer_code ? ' · ' + r.customer_code : ''}</span></>] as [string, () => void, React.ReactNode]),
    ...pages.map(([k, l]) => [k, () => nav(k), <>↪ Go to <b>{l}</b></>] as [string, () => void, React.ReactNode]),
  ];
  const go = (i: number) => { items[i]?.[1](); close(); };
  return <div className="ov" onClick={close}>
    <div className="pal" onClick={e => e.stopPropagation()}>
      <input autoFocus placeholder="Pallet number or tag (3+ characters), or a page name" value={q} onChange={e => setQ(e.target.value)}
        onKeyDown={e => { if (e.key === 'ArrowDown') setSel(Math.min(sel + 1, items.length - 1)); if (e.key === 'ArrowUp') setSel(Math.max(sel - 1, 0)); if (e.key === 'Enter') go(sel); }} />
      {items.map(([k, , label], i) => <div key={k + i} className={'it' + (i === sel ? ' on' : '')} onMouseEnter={() => setSel(i)} onClick={() => go(i)}>{label}</div>)}
      {q.trim().length >= 3 && items.length === 0 && <div className="it muted">Nothing found</div>}
      <div className="ft">↑ ↓ to choose · Enter to open · Esc to close. GCS, vehicle and user search come with their pages.</div>
    </div>
  </div>;
}
