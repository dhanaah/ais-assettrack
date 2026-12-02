// Shared pieces: table, EBS transfer table, action runner. Developed by RYZ Systems
import { ReactNode } from 'react';
import { api, Json, fmt } from './api';
import { toast } from './App';
import { statusBadge } from './pages/Pallets';

export type Col = [string, string | ((r: Json) => ReactNode), string?];   // [header, field or render, hint]

export function Table({ cols, rows, actions, empty = 'Nothing to show', onRow, rowKey }: { cols: Col[]; rows: Json[]; actions?: (r: Json) => ReactNode; empty?: string; onRow?: (r: Json) => void; rowKey?: (r: Json, i: number) => string }) {
  if (!rows.length) return <div className="empty">{empty}</div>;
  return <div style={{ overflowX: 'auto' }}><table>
    <thead><tr>{cols.map(([h, , t]) => <th key={h} title={t}>{h}</th>)}{actions && <th />}</tr></thead>
    <tbody>{rows.map((r, i) => <tr key={rowKey ? rowKey(r, i) : i} className={onRow ? 'click' : undefined} onClick={onRow ? () => onRow(r) : undefined}>
      {cols.map(([h, f]) => <td key={h}>{typeof f === 'function' ? f(r) : fmtCell(r[f], f)}</td>)}
      {actions && <td style={{ whiteSpace: 'nowrap' }} onClick={e => e.stopPropagation()}>{actions(r)}</td>}
    </tr>)}</tbody>
  </table></div>;
}
const fmtCell = (v: unknown, f: string) => v === null || v === undefined ? '' : /(_at|_ts|^ts|_date|_seen|_login|^created|^closed)$/.test(f) ? fmt(String(v)) : typeof v === 'boolean' ? (v ? '✓' : '') : String(v);

/** EBS sub-inventory transfers - each confirmed twice (EBS accepted + on-hand verified). */
export const TxnTable = ({ rows }: { rows: Json[] }) => <Table rows={rows} empty="No EBS transfers" cols={[
  ['LPN', 'lpn_no'], ['Reason', 'reason'], ['From', 'from_subinv'], ['To', 'to_subinv'], ['Qty', 'qty'], ['Status', r => statusBadge(r.status)], ['EBS txn', 'ebs_txn_id'],
  ['① EBS accepted', r => fmt(r.ack_at), 'EBS took the transfer'], ['② On-hand verified', r => fmt(r.verified_at), 'On-hand checked in EBS afterwards'], ['Tries', 'attempts'], ['Message', 'message']]} />;

/** POST an action, show the server's message, then reload. */
export async function act(path: string, body: unknown = {}, after?: () => void) {
  try {
    const r = await api<Json>(path, { method: 'POST', body });
    toast(r?.so_message || r?.gcs_message || r?.message || ('Done' + (r?.status ? ' · ' + r.status : '')));
    after?.();
    return r;
  } catch (e) { toast((e as Error).message, true); }
}

export const Btn = ({ children, onClick, title, primary, danger }: { children: ReactNode; onClick: () => void; title?: string; primary?: boolean; danger?: boolean }) =>
  <button className={'btn' + (primary ? '' : ' ghost')} style={danger ? { color: 'var(--red)', borderColor: '#fecaca' } : undefined} title={title} onClick={onClick}>{children}</button>;

/** Field spec for Form: [key, label, type?, options?, hint?]. type: text | number | password | date | check | select. */
export type Field = [string, string, string?, [string, string][]?, string?];

/** Simple form over a record: locked keys are read-only (e.g. kept in the Dispatch Planning Bench). */
export function Form({ fields, value, set, locked = [] }: { fields: Field[]; value: Json; set: (v: Json) => void; locked?: string[] }) {
  return <div className="row">{fields.map(([k, l, t = 'text', opts, hint]) => {
    const lk = locked.includes(k); const title = lk ? '🔒 Kept in the Dispatch Planning Bench - change it there' : hint;
    if (t === 'check') return <label key={k} className="small" title={title} style={{ display: 'flex', gap: 6, alignItems: 'center', paddingBottom: 8 }}><input type="checkbox" style={{ minWidth: 0 }} disabled={lk} checked={!!value[k]} onChange={e => set({ ...value, [k]: e.target.checked })} />{l}</label>;
    if (t === 'select') return <label key={k} className="f" title={title}>{l}<select disabled={lk} value={value[k] ?? ''} onChange={e => set({ ...value, [k]: e.target.value })}>{opts!.map(([v, x]) => <option key={v} value={v}>{x}</option>)}</select></label>;
    return <label key={k} className="f" title={title}>{l}<input type={t} readOnly={lk} style={lk ? { background: 'var(--soft)' } : undefined} value={value[k] ?? ''} onChange={e => set({ ...value, [k]: e.target.value })} /></label>;
  })}</div>;
}
