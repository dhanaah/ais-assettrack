// Masters: plants, customers (+ customer HHT pairing, API key), transporters, pallet types, tag rolls; Excel in/out per master. Developed by RYZ Systems
import { useEffect, useRef, useState } from 'react';
import { api, Json, fmt, token, API } from '../api';
import { can, toast, type Me } from '../App';
import { statusBadge } from './Pallets';
import { Table, Btn, Form, type Field } from '../ui';

const SECTIONS: [string, string][] = [['plants', 'Plants'], ['customers', 'Customers'], ['transporters', 'Transporters'], ['pallet-types', 'Pallet types'], ['tags', 'Tag rolls'], ['new-pallets', 'New pallets (cards)']];
const BENCH = (r: Json) => r?.from_bench ? <span className="b blue" title="Kept in the Dispatch Planning Bench - edit the 🔒 fields there" style={{ marginLeft: 6 }}>🔒 Bench</span> : null;
const FROM_GCS = (r: Json) => (r.notes || '').startsWith('Created automatically') ? <span className="b amber">from GCS</span> : null;

export default function Masters({ me }: { me: Me }) {
  const [sec, setSec] = useState('plants');
  return <>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Masters</h2>
      <div className="sub">Plants and customers marked 🔒 Bench come from the Dispatch Planning Bench (copied on every pull) - their 🔒 fields are edited there. Deleting a master that is already used only sets it inactive, so history stays correct.</div>
      <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>{SECTIONS.map(([k, l]) => <button key={k} className={'tab' + (sec === k ? ' on' : '')} onClick={() => setSec(k)}>{l}</button>)}</div>
    </div>
    {sec === 'plants' ? <Plants me={me} /> : sec === 'customers' ? <Customers me={me} /> : sec === 'transporters' ? <Transporters me={me} /> : sec === 'pallet-types' ? <PalletTypes me={me} /> : sec === 'new-pallets' ? <NewPallets me={me} /> : <Tags me={me} />}
  </>;
}

/** Excel strip: template with sample, current data, upload. */
function Mio({ me, kind, title, done }: { me: Me; kind: string; title: string; done: () => void }) {
  const fi = useRef<HTMLInputElement>(null); const [note, setNote] = useState<{ t: string; bad: boolean } | null>(null);
  if (!can(me, 'GLOBAL_MASTERS') && !(kind === 'transporters' && can(me, 'TRANSPORTER_MASTER'))) return null;
  const dl = async (path: string) => {
    try {
      const r = await fetch(API + path, { headers: { Authorization: 'Bearer ' + token() } });
      if (!r.ok) throw new Error((await r.json().catch(() => ({}))).detail || r.statusText);
      const fn = (r.headers.get('Content-Disposition') || '').match(/filename="?([^";]+)"?/)?.[1] ?? kind + '.xlsx';
      const a = document.createElement('a'); a.href = URL.createObjectURL(await r.blob()); a.download = fn; document.body.append(a); a.click(); a.remove();
    } catch (e) { toast((e as Error).message, true); }
  };
  const up = () => {
    const f = fi.current?.files?.[0]; if (!f) { toast('Choose the filled Excel file first', true); return; }
    const fd = new FormData(); fd.append('file', f);
    api<Json>(`/masters/${kind}/upload`, { method: 'POST', body: fd }).then(r => {
      const none = !r.inserted && !r.updated;
      setNote({ bad: r.errors.length > 0 || none, t: `${r.inserted} added · ${r.updated} updated` + (r.skipped ? ` · ${r.skipped} grey SAMPLE row(s) skipped` : '') + (r.errors.length ? ` · ${r.errors.length} error(s): ${r.errors.slice(0, 5).join(' | ')}` : '') + (none && !r.errors.length ? ' - nothing saved: the file has only the SAMPLE rows. Type your own codes and upload again.' : '') });
      if (fi.current) fi.current.value = ''; if (!r.errors.length && !none) done();
    }).catch(e => toast(e.message, true));
  };
  return <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap', border: '1px dashed var(--line)', borderRadius: 10, padding: '8px 12px', margin: '6px 0 12px' }}>
    <b className="small">📥 {title} from Excel:</b>
    <Btn onClick={() => dl(`/masters/${kind}/template.xlsx`)} title="Empty template with grey SAMPLE rows and hints">⬇ Template with sample</Btn>
    <Btn onClick={() => dl(`/masters/${kind}/data.xlsx`)} title="Everything saved now - edit and upload back">⬇ Current data</Btn>
    <input type="file" ref={fi} accept=".xlsx,.csv" style={{ minWidth: 0 }} />
    <button className="btn" onClick={up}>⬆ Upload</button>
    {note && <span className="small" style={{ color: note.bad ? 'var(--red)' : '#15803d', fontWeight: 600 }}>{note.t}</span>}
  </div>;
}

function useList<T = Json>(path: string, pick?: (x: Json) => T) {
  const [rows, setRows] = useState<T | null>(null);
  const load = () => api(path).then(x => setRows(pick ? pick(x) : x)).catch(e => toast(e.message, true));
  useEffect(() => { load(); }, [path]); // eslint-disable-line react-hooks/exhaustive-deps
  return [rows, load] as const;
}
const del = (kind: string, key: string | number, label: string, done: () => void) => {
  if (!confirm(`Delete ${label}?\n\nIf it was already used (pick lists, gate passes, pallets) it is set INACTIVE instead, so history stays correct.`)) return;
  api<Json>(`/masters/${kind}/${encodeURIComponent(String(key))}`, { method: 'DELETE' }).then(r => { toast(r.message ?? 'Deleted'); done(); }).catch(e => toast(e.message, true));
};
const nums = (d: Json, ks: string[]) => { ks.forEach(k => { d[k] = d[k] === '' || d[k] == null ? null : +d[k]; }); return d; };
const blanks = (d: Json) => { Object.keys(d).forEach(k => { if (d[k] === '') d[k] = null; }); return d; };

function Editor({ title, hint, fields, value, set, locked, save, close }: { title: string; hint?: string; fields: Field[]; value: Json; set: (v: Json) => void; locked?: string[]; save: () => void; close: () => void }) {
  return <div className="card" style={{ marginBottom: 16, border: '2px solid #818cf8' }}>
    <h2>{title}<span style={{ flex: 1 }} /><Btn onClick={close}>Close</Btn></h2>
    {hint && <div className="sub">{hint}</div>}
    <Form fields={fields} value={value} set={set} locked={locked} />
    <div style={{ marginTop: 12 }}><button className="btn" onClick={save}>Save</button></div>
  </div>;
}

/* ---------- plants ---------- */
const PLANT_F: Field[] = [['code', 'Code', 'text', undefined, 'Short plant code used everywhere, e.g. AAC'], ['name', 'Name'], ['city', 'City'], ['state', 'State'], ['gstin', 'GSTIN'], ['address', 'Address (challan)'],
  ['pallet_prefix', 'Pallet prefix'], ['tag_from', 'Tag from', 'number'], ['tag_to', 'Tag to', 'number'], ['challan_source', 'Challan', 'select', [['APP', 'APP'], ['ORACLE', 'ORACLE']]], ['app_challan_series', 'App series'],
  ['holding_days_default', 'Hold days', 'number', undefined, 'Default customer holding limit'], ['wms_stale_hours', 'WMS stale after (h)', 'number'], ['ebs_org_id', 'EBS org id'],
  ['gcs_plant_name', 'Plant name in GCS file', 'text', undefined, 'How the GCS file writes this plant (column AC, e.g. Chennai)'],
  ['gcs_print_mode', 'GCS auto print', 'select', [['OFF', 'Off'], ['WINDOWS', 'Windows printer (shared / network name)'], ['RAW9100', 'Printer IP, direct (port 9100)']]], ['gcs_printer', 'GCS printer (name or IP[:9100])'],
  ['gcs_copies', 'Copies', 'number'], ['gcs_font_pct', 'GCS font size %', 'select', [['88', '88 - Compact (standard)'], ['100', '100 - Large'], ['80', '80 - Small']]], ['pallet_hsn', 'Default pallet HSN (challan)'],
  ['challan_copies', 'Challan copies', 'select', [['3', '3 - Original / Duplicate / Triplicate'], ['2', '2 - Original / Duplicate'], ['1', '1 - Original only']]]];
const PLANT_0 = { challan_source: 'APP', holding_days_default: 30, wms_stale_hours: 4, gcs_print_mode: 'OFF', gcs_copies: 1, gcs_font_pct: '88', challan_copies: '3' };

function Plants({ me }: { me: Me }) {
  const [rows, load] = useList<Json[]>('/plants'); const [ed, setEd] = useState<Json>(null); const G = can(me, 'GLOBAL_MASTERS');
  const save = () => api('/plants', { method: 'POST', body: nums(blanks({ ...ed }), ['tag_from', 'tag_to', 'holding_days_default', 'wms_stale_hours', 'gcs_copies', 'gcs_font_pct', 'challan_copies']) })
    .then(() => { toast(`Plant ${String(ed.code).toUpperCase()} saved`); setEd(null); load(); }).catch(e => toast(e.message, true));
  return <>
    {ed && <Editor title={ed._new ? 'Add plant' : 'Edit plant ' + ed.code} hint="Name and GSTIN print on the challan. Tag from / to = the pallet tag number series of this plant." fields={PLANT_F} value={ed} set={setEd} locked={ed.from_bench ? ['code', 'name'] : ed._new ? [] : ['code']} save={save} close={() => setEd(null)} />}
    <div className="card">
      <h2>Plants<span style={{ flex: 1 }} />{G && <Btn primary onClick={() => setEd({ ...PLANT_0, _new: true })}>+ Add plant</Btn>}</h2>
      <Mio me={me} kind="plants" title="Plants" done={load} />
      {rows && rows.length === 0 && <div className="err" style={{ fontWeight: 600 }}>{G ? 'No plant yet - press "+ Add plant" to create the first plant.' : 'No plant yet - ask the central admin to add your plant.'}</div>}
      {rows ? <Table rows={rows} cols={[['Code', r => <><b>{r.code}</b>{BENCH(r)}</>], ['Name', 'name'], ['City', 'city'], ['GSTIN', 'gstin'], ['Prefix', 'pallet_prefix'], ['Tag series', r => r.tag_from ? `${r.tag_from}-${r.tag_to ?? ''}` : ''], ['Challan', 'challan_source'], ['Series', 'app_challan_series'],
        ['Hold days', 'holding_days_default'], ['GCS printer', r => r.gcs_print_mode && r.gcs_print_mode !== 'OFF' ? `${r.gcs_printer ?? ''} (${r.gcs_print_mode})` : 'off'], ['GCS FTP folder', 'gcs_folder'], ['Active', r => r.active ? '✓' : '']]}
        actions={G ? r => <div className="acts"><Btn onClick={() => { setEd({ ...r, gcs_font_pct: String(r.gcs_font_pct ?? 88), challan_copies: String(r.challan_copies ?? 3) }); scrollTo(0, 0); }}>Edit</Btn>
          {r.from_bench ? <Btn danger onClick={() => toast('Bench plant - remove it in the Dispatch Planning Bench. The next Bench pull then unlocks it here.', true)}>Delete</Btn> : <Btn danger onClick={() => del('plants', r.code, 'plant ' + r.code, load)}>Delete</Btn>}</div> : undefined} /> : <div className="empty">Loading…</div>}
    </div>
  </>;
}

/* ---------- customers ---------- */
function Customers({ me }: { me: Me }) {
  const [rows, load] = useList<Json[]>('/customers'); const [plants] = useList<Json[]>('/plants');
  const [ed, setEd] = useState<Json>(null); const [dev, setDev] = useState<Json>(null); const [q, setQ] = useState(''); const G = can(me, 'GLOBAL_MASTERS');
  const F: Field[] = [['code', 'Code (Oracle customer no.)'], ['name', 'Name (exactly as on the GCS)'], ['plant_code', 'Plant', 'select', (plants ?? []).map(p => [p.code, `${p.code} ${p.name}`] as [string, string])],
    ['ctype', 'Type', 'select', [['OEM', 'OEM'], ['OES', 'OES'], ['AFM', 'AFM']]], ['ship_to', 'Ship to'], ['city', 'City'], ['state', 'State'], ['gstin', 'GSTIN'], ['address', 'Address'],
    ['email_to', 'Email to', 'text', undefined, 'Overdue reminders go here; ; between addresses'], ['email_cc', 'Email cc'], ['contact_name', 'Contact name'], ['contact_mobile', 'Contact mobile'],
    ['holding_limit_days', 'Hold days', 'number', undefined, 'Blank = plant default'], ['reminder_every_days', 'Remind every (days)', 'number'], ['escalation_days', 'Escalate after (days)', 'number'],
    ['return_mode', 'Return mode', 'select', [['B', 'B - slip at IN gate'], ['A', 'A - customer challan']]], ['chargeable', 'Chargeable', 'check'], ['active', 'Active', 'check']];
  const save = () => {
    const d = nums(blanks({ ...ed }), ['holding_limit_days', 'reminder_every_days', 'escalation_days']); d.code = String(d.code ?? '').trim().toUpperCase();
    api('/customers', { method: 'POST', body: d }).then(() => { toast('Customer ' + d.code + ' saved'); setEd(null); load(); }).catch(e => toast(e.message, true));
  };
  const key = (r: Json) => { if (!confirm(`Issue a new API key for ${r.code}? The old key stops working.`)) return; api<Json>(`/customers/${r.plant_code}/${encodeURIComponent(r.code)}/api-key`, { method: 'POST' }).then(k => prompt(`API key for ${r.code} (shown once, copy now):`, k.api_key)).catch(e => toast(e.message, true)); };
  const list = (rows ?? []).filter(r => !q || [r.code, r.bench_code, r.name, r.plant_code, r.city].join(' ').toLowerCase().includes(q.toLowerCase()));
  return <>
    {dev && <CustDevices c={dev} close={() => setDev(null)} />}
    {ed && <Editor title={ed._new ? 'Add customer' : 'Edit customer ' + ed.code} hint="Mail ids, hold / reminder days, return mode and chargeable are AssetTrack-only. Bench customers keep name, type, GSTIN, address, city, state and active from the Bench."
      fields={F} value={ed} set={setEd} locked={ed.from_bench ? ['code', 'plant_code', 'name', 'ctype', 'gstin', 'address', 'city', 'state', 'active'] : []} save={save} close={() => setEd(null)} />}
    <div className="card">
      <h2>Customers<span style={{ flex: 1 }} />{G && <Btn primary onClick={() => setEd({ plant_code: me.plant ?? plants?.[0]?.code ?? '', ctype: 'OEM', return_mode: 'B', chargeable: true, active: true, _new: true })}>+ Add customer</Btn>}</h2>
      <div className="sub">🔒 Bench customers come from the Bench Customer Master (code = Oracle customer no.). New customers on a GCS file are added by themselves (marked "from GCS").</div>
      <Mio me={me} kind="customers" title="Customers" done={load} />
      <div className="row" style={{ marginBottom: 10 }}><label className="f">Find<input value={q} onChange={e => setQ(e.target.value)} placeholder="Code, name, plant, city" style={{ minWidth: 240 }} /></label></div>
      {rows ? <Table rows={list} cols={[['Code', r => <><b>{r.code}</b>{BENCH(r)}</>], ['Bench code', 'bench_code'], ['Name', 'name'], ['Type', 'ctype'], ['Plant', 'plant_code'], ['City', 'city'], ['Email to', 'email_to'], ['Hold', 'holding_limit_days'], ['Remind', 'reminder_every_days'], ['Escalate', 'escalation_days'],
        ['Charge', r => r.chargeable ? 'Y' : 'N'], ['Return', 'return_mode'], ['API key', r => r.api_key_prefix ? r.api_key_prefix + '…' : ''], ['Note', FROM_GCS], ['Active', r => r.active ? '✓' : '']]}
        actions={r => <div className="acts">{G && <Btn onClick={() => { setEd({ ...r }); scrollTo(0, 0); }}>Edit</Btn>}
          {G && (r.from_bench ? <Btn danger onClick={() => toast('Bench customer - delete or deactivate it in the Bench Customer Master.', true)}>Delete</Btn> : <Btn danger onClick={() => del('customers', r.id, 'customer ' + r.code, load)}>Delete</Btn>)}
          {G && <Btn onClick={() => { setDev(r); scrollTo(0, 0); }} title="Pair an HHT at this customer for Option A return slips">📱 HHT</Btn>}
          <Btn onClick={() => key(r)} title="Key for the customer's own system (external API)">API key</Btn></div>} /> : <div className="empty">Loading…</div>}
    </div>
  </>;
}

function CustDevices({ c, close }: { c: Json; close: () => void }) {
  const [list, setList] = useState<Json[]>([]); const [pair, setPair] = useState<Json>(null); const [label, setLabel] = useState('');
  const load = () => api<Json[]>(`/customers/${c.id}/devices`).then(l => { setList(l); setLabel(`${c.code} HHT ${l.filter(d => !d.revoked).length + 1}`); }).catch(e => toast(e.message, true));
  useEffect(() => { load(); }, [c.id]); // eslint-disable-line react-hooks/exhaustive-deps
  return <div className="card" style={{ marginBottom: 16, border: '2px solid #818cf8' }}>
    <h2>HHT at customer {c.code} · {c.name}<span style={{ flex: 1 }} /><Btn onClick={close}>Close</Btn></h2>
    <div className="sub">A paired HHT makes Option A return slips at the customer site. On AIS Wi-Fi / VPN it talks to this server directly; elsewhere it uses the internet address of the customer API (set by IT). Each HHT has its own key - remove one without affecting the others.</div>
    {pair && <div style={{ display: 'flex', gap: 18, flexWrap: 'wrap', alignItems: 'center', border: '2px solid #16a34a', borderRadius: 12, padding: 12, margin: '8px 0' }}>
      <div style={{ width: 240, background: '#fff', borderRadius: 8 }} dangerouslySetInnerHTML={{ __html: pair.qr_svg }} />
      <div style={{ flex: 1, minWidth: 260 }}><b>Scan this QR on the customer HHT: Login screen › Customer device</b>
        <p>Device "{pair.label}" · AIS network: {(pair.lan ?? []).join(', ')}</p>
        <p style={pair.wan ? undefined : { color: 'var(--red)', fontWeight: 700 }}>{pair.wan ? `Internet: ${pair.wan}` : 'Internet address not set yet - this HHT works only on the AIS network until IT publishes the customer API (the HHT can take the address later in its Settings).'}</p>
        <p className="muted small">The QR holds the device key and is shown only now. Do not photograph or share it.</p></div>
    </div>}
    <Table rows={list} empty="No HHT paired yet" cols={[['Device', 'label'], ['Paired', 'created_at'], ['By', 'created_by'], ['Last seen', 'last_seen'], ['Route', r => r.last_route === 'LAN' ? 'AIS network' : r.last_route === 'WAN' ? 'Internet' : ''], ['App', 'app_version'], ['Status', r => statusBadge(r.revoked ? 'REMOVED' : 'ACTIVE')]]}
      actions={r => r.revoked ? null : <Btn danger onClick={() => { if (confirm(`Remove HHT "${r.label}"? It stops working at once.`)) api(`/customers/${c.id}/devices/${r.id}`, { method: 'DELETE' }).then(() => { toast('Removed'); load(); }).catch(e => toast(e.message, true)); }}>Remove</Btn>} />
    <div className="row" style={{ marginTop: 12 }}>
      <label className="f">Name for the new HHT<input value={label} onChange={e => setLabel(e.target.value)} /></label>
      <button className="btn" onClick={() => api<Json>(`/customers/${c.id}/devices`, { method: 'POST', body: { label } }).then(r => { setPair(r); load(); }).catch(e => toast(e.message, true))}>📱 Pair new HHT</button>
    </div>
  </div>;
}

/* ---------- transporters ---------- */
function Transporters({ me }: { me: Me }) {
  const [rows, load] = useList<Json[]>('/transporters'); const [ed, setEd] = useState<Json>(null); const GT = can(me, 'GLOBAL_MASTERS', 'TRANSPORTER_MASTER');
  const F: Field[] = [['code', 'Code'], ['name', 'Name'], ['gstin', 'GSTIN'], ['contact_name', 'Contact name'], ['contact_mobile', 'Contact mobile'], ['email', 'Email'],
    ['plant_codes', 'Plants (; separated)', 'text', undefined, me.plant && !can(me, 'GLOBAL_MASTERS') ? 'Your plant is always kept; other plants on the transporter are not removed' : undefined], ['vehicles', 'Vehicles (; separated)'], ['active', 'Active', 'check']];
  const save = () => { const d = blanks({ ...ed }); d.code = String(d.code ?? '').trim().toUpperCase(); api('/transporters', { method: 'POST', body: d }).then(() => { toast('Transporter ' + d.code + ' saved'); setEd(null); load(); }).catch(e => toast(e.message, true)); };
  return <>
    {ed && <Editor title={ed._new ? 'Add transporter' : 'Edit transporter ' + ed.code} fields={F} value={ed} set={setEd} locked={ed._new ? [] : ['code']} save={save} close={() => setEd(null)} />}
    <div className="card">
      <h2>Transporters<span style={{ flex: 1 }} />{GT && <Btn primary onClick={() => setEd({ plant_codes: me.plant ?? '', active: true, _new: true })}>+ Add transporter</Btn>}</h2>
      <div className="sub">New transporters on a GCS file are added by themselves, with the vehicle numbers they bring.</div>
      <Mio me={me} kind="transporters" title="Transporters" done={load} />
      {rows ? <Table rows={rows} cols={[['Code', r => <b>{r.code}</b>], ['Name', 'name'], ['Contact', 'contact_name'], ['Mobile', 'contact_mobile'], ['Plants', 'plant_codes'], ['Vehicles', r => <span className="wrap" style={{ display: 'inline-block', maxWidth: 300 }}>{r.vehicles}</span>], ['Note', FROM_GCS], ['Active', r => r.active ? '✓' : '']]}
        actions={GT ? r => <div className="acts"><Btn onClick={() => { setEd({ ...r }); scrollTo(0, 0); }}>Edit</Btn><Btn danger onClick={() => del('transporters', r.code, 'transporter ' + r.code, load)}>Delete</Btn></div> : undefined} /> : <div className="empty">Loading…</div>}
    </div>
  </>;
}

/* ---------- pallet types ---------- */
function PalletTypes({ me }: { me: Me }) {
  const [pt, load] = useList<Json>('/pallet-types'); const [ed, setEd] = useState<Json>(null); const G = can(me, 'GLOBAL_MASTERS');
  const F: Field[] = [['code', 'Type code'], ['description', 'Description'], ['hsn', 'HSN'], ['value', 'Value per pallet (Rs)', 'number', undefined, 'Printed on the challan'], ['length_mm', 'Length (mm)', 'number'], ['width_mm', 'Width (mm)', 'number'], ['height_mm', 'Height (mm)', 'number'], ['weight_kg', 'Weight (kg)', 'number'], ['colour', 'Colour'], ['material', 'Material'], ['is_default', 'Default type', 'check', undefined, 'The central default for pallets first seen on a pallet card whose letters are not a known type - only one type can be the default']];
  const save = () => { const d = nums({ ...ed }, ['value', 'length_mm', 'width_mm', 'height_mm', 'weight_kg']); d.is_default = !!d.is_default; d.code = String(d.code ?? '').toUpperCase(); api('/pallet-types', { method: 'POST', body: d }).then(() => { toast('Pallet type saved'); setEd(null); load(); }).catch(e => toast(e.message, true)); };
  return <>
    {ed && <Editor title={ed._new ? 'Add pallet type' : 'Edit pallet type ' + ed.code} fields={F} value={ed} set={setEd} locked={ed._new ? [] : ['code']} save={save} close={() => setEd(null)} />}
    <div className="card">
      <h2>Pallet types · value on the challan<span style={{ flex: 1 }} />{G && <Btn primary onClick={() => setEd({ description: 'Returnable pallet', _new: true })}>+ Add pallet type</Btn>}</h2>
      {pt?.missing?.length > 0 && <div className="err" style={{ fontWeight: 700, margin: '6px 0' }}>⚠ Pallet types in use without a master (no value on the challan): {pt.missing.join(', ')}</div>}
      <Mio me={me} kind="pallet-types" title="Pallet types" done={load} />
      {pt ? <Table rows={pt.types} cols={[['Type', r => <b>{r.code}</b>], ['Description', 'description'], ['HSN', 'hsn'], ['Value / pallet (Rs)', r => r.value == null ? <b className="err">not set</b> : Number(r.value).toLocaleString('en-IN', { minimumFractionDigits: 2 })],
        ['L × W × H (mm)', r => r.length_mm || r.width_mm || r.height_mm ? `${r.length_mm ?? '-'} × ${r.width_mm ?? '-'} × ${r.height_mm ?? '-'}` : ''], ['Weight (kg)', 'weight_kg'], ['Colour', 'colour'], ['Material', 'material'], ['Default', r => r.is_default ? <span className="b blue" title="Central default type for new card pallets">Default</span> : ''], ['Updated', 'updated_at'], ['Active', r => r.active ? '✓' : '']]}
        actions={G ? r => <div className="acts"><Btn onClick={() => { setEd({ ...r }); scrollTo(0, 0); }}>Edit</Btn><Btn danger onClick={() => del('pallet-types', r.code, 'pallet type ' + r.code, load)}>Delete</Btn></div> : undefined} /> : <div className="empty">Loading…</div>}
    </div>
  </>;
}

/* ---------- new pallets from pallet cards (moving to QR slowly) ---------- */
type SortKey = 'card_no' | 'home_plant' | 'seen_count' | 'first_seen_at' | 'last_seen_at';
const cut = (v: unknown, n: number) => { const t = v == null ? '' : String(v); return <span title={t.length > n ? t : undefined}>{t.length > n ? t.slice(0, n) + '…' : t}</span>; };
async function xlsx(name: string) {
  try { const t = await api<Json>('/auth/ticket', { method: 'POST', body: {} }); location.href = `/api/v1/reports/export/${name}.xlsx?tok=${encodeURIComponent(t.ticket)}`; }
  catch (e) { toast((e as Error).message, true); }
}
function NewPallets({ me }: { me: Me }) {
  const [rows, load] = useList<Json[]>('/card-pallets/pending'); const [mig, loadMig] = useList<Json[]>('/reports/qr-migration');
  const [plants, setPlants] = useState<Json[]>([]); const [types, setTypes] = useState<Json[]>([]);
  const [ed, setEd] = useState<Record<string, Json>>({}); const [sel, setSel] = useState<Set<string>>(new Set());
  const [q, setQ] = useState(''); const [sort, setSort] = useState<SortKey>('first_seen_at'); const [desc, setDesc] = useState(false);
  const G = can(me, 'GLOBAL_MASTERS');
  useEffect(() => { api<Json[]>('/plants').then(setPlants).catch(() => {}); api<Json>('/pallet-types').then(x => setTypes((x.types || []).filter((t: Json) => t.active))).catch(() => {}); }, []);
  useEffect(() => { if (rows) setSel(new Set(rows.filter(r => !r.typo_of && r.pallet_type).map(r => r.pallet_no))); }, [rows]);   // probable typos are never pre-ticked
  const v = (r: Json, k: string) => ed[r.pallet_no]?.[k] ?? r[k];
  const setV = (r: Json, k: string, x: string) => setEd({ ...ed, [r.pallet_no]: { ...ed[r.pallet_no], [k]: x } });
  const shown = (rows || []).filter(r => !q || [r.card_no, r.pallet_no, r.home_plant, r.typo_of].join(' ').toUpperCase().includes(q.toUpperCase()))
    .sort((a, b) => { const x = a[sort] ?? '', y = b[sort] ?? ''; const c = x < y ? -1 : x > y ? 1 : 0; return desc ? -c : c; });
  const flip = (no: string) => { const n = new Set(sel); n.has(no) ? n.delete(no) : n.add(no); setSel(n); };
  const done = () => { setEd({}); load(); loadMig(); };
  const confirm = () => {
    const items = shown.filter(r => sel.has(r.pallet_no)).map(r => ({ pallet_no: r.pallet_no, home_plant: v(r, 'home_plant'), pallet_type: v(r, 'pallet_type') }));
    if (!items.length) return toast('Tick the pallets to confirm', true);
    api<Json>('/card-pallets/confirm', { method: 'POST', body: { items } }).then(x => { toast(`${x.confirmed} pallet(s) confirmed`); done(); }).catch(e => toast(e.message, true));
  };
  const reject = () => {
    const nos = shown.filter(r => sel.has(r.pallet_no)).map(r => r.pallet_no);
    if (!nos.length) return toast('Tick the wrong numbers to reject', true);
    const reason = prompt(`Reject ${nos.length} number(s)? They are closed (not deleted). Reason:`, 'typing mistake on the pallet card'); if (!reason) return;
    api<Json>('/card-pallets/reject', { method: 'POST', body: { pallet_nos: nos, reason } }).then(x => { toast(`${x.rejected} rejected`); done(); }).catch(e => toast(e.message, true));
  };
  return <>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2 style={{ flexWrap: 'nowrap' }}>Moving to QR · progress<span style={{ flex: 1 }} /><Btn onClick={() => xlsx('card-pallets')} title="All card pallets with their state, as Excel">⬇ Excel</Btn></h2>
      {mig ? <Table rows={mig} empty="No pallets yet." cols={[['Plant', 'plant'], ['QR tracked', 'qr_tracked', 'Pallets with a QR label (incl. card pallets bound to their QR)'], ['Card only', 'card_only', 'Confirmed card pallets still without a QR'],
        ['Waiting', r => r.pending ? <span className="b amber">{r.pending}</span> : 0, 'Seen on a card, waiting for confirmation below'], ['Total', 'total'],
        ['% QR', r => <b style={{ color: r.qr_pct >= 90 ? 'var(--green, #047857)' : undefined }}>{r.qr_pct}%</b>, 'Set the cut-off date (no untagged pallet leaves the plant) once this stays above 90%']]} /> : <div className="empty">Loading…</div>}
    </div>
    <div className="card">
      <h2 style={{ flexWrap: 'nowrap', gap: 8 }}>New pallets · from card scans {rows && <span className="b amber">{rows.length} waiting</span>}<span style={{ flex: 1 }} />
        <input value={q} onChange={e => setQ(e.target.value)} placeholder="Search number / plant" title="Searches as you type" style={{ width: 170 }} />
        <select value={sort} onChange={e => setSort(e.target.value as SortKey)} title="Sort by">
          <option value="first_seen_at">First seen</option><option value="last_seen_at">Last seen</option><option value="card_no">Card number</option><option value="home_plant">Plant</option><option value="seen_count">Scans</option></select>
        <Btn onClick={() => setDesc(!desc)} title="Ascending / descending">{desc ? '▼' : '▲'}</Btn>
        <Btn onClick={() => xlsx('new-pallets')} title="This list as Excel">⬇ Excel</Btn>
        {G && <Btn danger onClick={reject} title="Close wrong numbers (typing mistakes) - kept in history with the reason">Reject</Btn>}
        {G && <Btn primary onClick={confirm} title="Confirm the ticked rows with the plant and type shown">Confirm {sel.size} selected</Btn>}</h2>
      <div className="sub">A pallet card scan with an unknown pallet number creates the pallet here. Plant and type are filled in automatically (plant from the card, else the scanner's plant; type from the letters, else the default type) - change them if wrong, then Confirm. Rows marked "typing slip?" are not ticked. The first scan of the pallet's QR label binds it by itself.</div>
      {rows ? <Table rows={shown} rowKey={r => r.pallet_no} empty="Nothing waiting - every card pallet is confirmed." cols={[
        ['', r => <input type="checkbox" style={{ minWidth: 0 }} checked={sel.has(r.pallet_no)} onChange={() => flip(r.pallet_no)} />],
        ['Card pallet', r => <b>{r.card_no}</b>, 'Pallet number printed on the pallet card'],
        ['Plant', r => G ? <select value={v(r, 'home_plant')} onChange={e => setV(r, 'home_plant', e.target.value)} style={{ minWidth: 0 }}>{plants.map(p => <option key={p.code} value={p.code}>{p.code}</option>)}</select> : r.home_plant, 'Owner plant - filled in automatically, can be changed'],
        ['Pallet type', r => G ? <select value={v(r, 'pallet_type') ?? ''} onChange={e => setV(r, 'pallet_type', e.target.value)} style={{ minWidth: 0 }}><option value="">choose…</option>{types.map(t => <option key={t.code} value={t.code}>{t.code}</option>)}</select> : r.pallet_type, 'From the letters of the number when that type exists, else the default type'],
        ['Scans', 'seen_count', 'How often this number was scanned'], ['First seen', r => fmt(r.first_seen_at)], ['Last seen', r => fmt(r.last_seen_at)],
        ['At', r => cut(`${r.location_plant ?? ''} ${r.zone ?? ''}`.trim(), 14)],
        ['Note', r => r.typo_of ? <span className="b amber" title={`Seen once and one character away from ${r.typo_of} - probably a typing slip`}>typing slip? ({r.typo_of})</span> : '']]} /> : <div className="empty">Loading…</div>}
    </div>
  </>;
}

/* ---------- tag rolls ---------- */
function Tags({ me }: { me: Me }) {
  const [rows, load] = useList<Json[]>('/tag-batches'); const [f, setF] = useState<Json>({ plant_code: me.plant ?? '' });
  const n = +f.tag_to - +f.tag_from + 1;
  const save = () => api('/tag-batches', { method: 'POST', body: { ...f, plant_code: String(f.plant_code ?? '').toUpperCase(), tag_from: +f.tag_from, tag_to: +f.tag_to } })
    .then(() => { toast('Tag roll saved'); setF({ plant_code: me.plant ?? '' }); load(); }).catch(e => toast(e.message, true));
  return <div className="card">
    <h2>Pallet tag rolls (tag batches)</h2>
    <div className="sub">Pallet tags (QR / RFID labels) come in numbered rolls. When a roll arrives, enter its first and last number: every tag in that range becomes IN STOCK for the plant. A tag stuck on a pallet (HHT: tag replace) moves to ON PALLETS and the tag it replaces becomes RETIRED. A number outside every saved roll is refused, so wrong or copied labels cannot be used. Only needed for numbered tags - the printed pallet QR works without this.</div>
    {rows ? <Table rows={rows} empty="No tag roll saved yet." cols={[['Roll / batch', 'batch_no'], ['Plant', 'plant_code'], ['First tag', 'tag_from'], ['Last tag', 'tag_to'], ['Tags', r => (r.tag_to - r.tag_from + 1).toLocaleString('en-IN')], ['Supplier', 'vendor'], ['Received', r => fmt(r.received_date)],
      ['In stock', r => r.counts?.IN_STOCK ?? 0], ['On pallets', r => r.counts?.ASSIGNED ?? 0], ['Retired', r => r.counts?.RETIRED ?? 0]]} /> : <div className="empty">Loading…</div>}
    {can(me, 'TAG_SERIES') && <><h3 className="small muted" style={{ margin: '16px 0 6px' }}>RECEIVE A NEW TAG ROLL</h3>
      <Form value={f} set={setF} fields={[['batch_no', 'Roll / batch no', 'text', undefined, 'e.g. ROLL-2026-01'], ['plant_code', 'Plant'], ['tag_from', 'First tag no. on the roll', 'number'], ['tag_to', 'Last tag no. on the roll', 'number'], ['vendor', 'Supplier']]} locked={me.plant ? ['plant_code'] : []} />
      <div className="row" style={{ marginTop: 10 }}><button className="btn" onClick={save} disabled={!f.batch_no || !f.plant_code || !f.tag_from || !f.tag_to}>Save tag roll</button>{n > 0 && <span className="muted small">= {n.toLocaleString('en-IN')} tags</span>}</div></>}
  </div>;
}
