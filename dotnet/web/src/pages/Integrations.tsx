// Dispatch Planning Bench link and GCS inbox (FTP) settings. Developed by RYZ Systems
import { useEffect, useRef, useState } from 'react';
import { api, Json, fmt } from '../api';
import { can, toast, type Me, type Nav } from '../App';
import { statusBadge } from './Pallets';
import { Table, Btn, Form, type Field } from '../ui';

const Kpi = ({ l, v, d, bad }: { l: string; v: React.ReactNode; d?: string; bad?: boolean }) =>
  <div className="kpi" style={{ ['--c' as string]: bad ? 'var(--red)' : 'var(--blue)' }} title={d}><div className="l">{l}</div><div className="v" style={{ fontSize: 22, color: bad ? 'var(--red)' : undefined }}>{v}</div>{d && <div className="d" style={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>{d}</div>}</div>;

export function BenchLink({ me, nav }: { me: Me; nav: Nav }) {
  const [r, setR] = useState<Json>(null); const [c, setC] = useState<Json>({}); const [plants, setPlants] = useState<Json[]>([]); const [trips, setTrips] = useState<Json[]>([]); const [adv, setAdv] = useState(false);
  const edit = can(me, 'INTEGRATION_CONFIG');
  const load = () => {
    api('/integrations/dispatch-bench').then(x => { setR(x); setC({ ...x.settings, bench_password: '', bench_sql_password: '' }); }).catch(e => toast(e.message, true));
    api<Json[]>('/picklists').then(p => setTrips(p.filter(x => x.source === 'BENCH' || (x.ext_ref && x.source !== 'GCS')))).catch(() => {});
  };
  useEffect(() => { load(); api<Json[]>('/plants').then(setPlants).catch(() => {}); }, []);
  if (!r) return <div className="empty">Loading…</div>;
  const st = r.status, ms = st.masters ?? {}, miss: string[] = ms.missing_oracle_no ?? [];
  const way = st.way === 'SQL' ? 'SQL - Bench tables' : 'API - Bench web server';
  const save = () => api('/integrations/dispatch-bench', { method: 'POST', body: { ...c, bench_interval_sec: +c.bench_interval_sec || 60, bench_days: +c.bench_days || 3 } }).then(() => { toast('Saved'); load(); }).catch(e => toast(e.message, true));
  const ADV: Field[] = [['bench_url', 'Bench server URL (API)', 'text', undefined, 'Only for a portable / SQLite Bench, or as fallback when the SQL read fails. e.g. http://BENCH-PC-IP:8765'],
    ['bench_user', 'Bench user (API)', 'text', undefined, 'A Workbench login kept only for AssetTrack'], ['bench_password', 'Password (API)', 'password', undefined, r.settings.bench_password ? 'Saved - leave blank to keep' : ''],
    ['bench_sql_database', 'Bench SQL databases', 'text', undefined, 'AIS_DPB_* = every Bench plant database. Change only to limit it.'], ['bench_sql_server', 'Bench SQL Server', 'text', undefined, 'Blank = same as AssetTrack. Only when the Bench is on another SQL Server.'],
    ['bench_sql_user', 'SQL login', 'text', undefined, "Normally blank: bench_reader.sql gives AssetTrack's own login read rights"], ['bench_sql_password', 'SQL password', 'password', undefined, 'Only with a SQL login. Blank = keep.'],
    ['bench_sql_schema', 'Schema', 'text', undefined, 'Normally dbo'], ['bench_plant', 'Default AIS plant', 'select', [['', '— from the Bench —'], ...plants.map(p => [p.code, `${p.code} ${p.name}`] as [string, string])], 'Set only if the Bench has no plant list'],
    ['bench_plant_map', 'Bench plant → AIS plant', 'text', undefined, 'e.g. 3001=CHN;TALOJA=TLJ - only where codes differ'], ['bench_customer_map', 'Bench customer → AssetTrack customer', 'text', undefined, 'e.g. HVF1=HMIL1 - only where codes differ'],
    ['bench_interval_sec', 'Pull every (seconds)', 'number', undefined, 'Also pulled at once whenever an HHT syncs'], ['bench_days', 'Look back (days)', 'number', undefined, 'Trips older than this are not read']];
  return <>
    <div className="kpis">
      <Kpi l={`Auto pull every ${r.settings.bench_interval_sec} s`} v={r.settings.bench_enabled ? 'ON' : 'OFF'} bad={!r.settings.bench_enabled} />
      <Kpi l="Reads" v={st.way || '—'} d={way} />
      <Kpi l="Last successful pull" v={fmt(st.last_ok) || '—'} />
      <Kpi l="Trips created (last pull)" v={st.created ?? 0} d={`${st.lpns ?? 0} LPN received`} />
      <Kpi l="Errors" v={st.last_error ? 'ERROR' : 'OK'} d={st.last_error || 'no errors'} bad={!!st.last_error} />
    </div>
    <div className="card" style={{ marginBottom: 16, borderLeft: '5px solid ' + (ms.ok === false || miss.length ? 'var(--amber)' : 'var(--blue)') }}>
      <h2>🔒 Shared masters from the Bench</h2>
      <div className="sub" style={{ margin: 0 }}>{ms.ok === false ? 'Not read: ' + (ms.error ?? '') : ms.ok ? `${ms.plants} plant(s) · ${ms.customers} customer(s) copied · ${ms.changed ?? 0} changed in the last pull` : 'Not read yet (first pull pending).'} Plant + Customer are owned by the Bench and copied here one way on every pull.</div>
      {miss.length > 0 && <div style={{ color: '#b45309', fontWeight: 600, marginTop: 6 }}>No Oracle customer no. in the Bench (not copied): {miss.join(', ')} - set it in Bench › Customers › 📇 Company directory.</div>}
    </div>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Dispatch Planning Bench link (all customers)</h2>
      <div className="sub">The Bench plans each trip, reserves the part cards and runs PDI. AssetTrack reads every Bench trip and its cards, makes pick list DB-&lt;plant&gt;-&lt;trip&gt;, and the HHT binds pallets to those cards; challan, OUT gate and pallet returns then run here. Card PDI: Accepted loads · Pending / Hold wait · Rejected is stopped.</div>
      <Form value={c} set={setC} fields={[['bench_enabled', 'Auto pull ON', 'check'], ['bench_source', 'Read the Bench from', 'select', [['AUTO', 'Automatic (recommended)'], ['SQL', 'SQL - Bench tables'], ['API', 'API - Bench web server']], 'Automatic: the Bench tables on the same SQL Server, otherwise the Bench web server. Now: ' + way]]} locked={edit ? [] : ['bench_enabled', 'bench_source']} />
      <div style={{ margin: '10px 0' }}><a href="#" onClick={e => { e.preventDefault(); setAdv(!adv); }}>{adv ? '▾' : '▸'} Advanced settings - normally not needed</a></div>
      {adv && <Form value={c} set={setC} fields={ADV} locked={edit ? [] : ADV.map(f => f[0])} />}
      {edit && <div className="row" style={{ marginTop: 12 }}>
        <button className="btn" onClick={save}>Save</button>
        <Btn onClick={() => api<Json>('/integrations/dispatch-bench/pull', { method: 'POST' }).then(x => { toast(`Pulled (${x.source}): ${x.dispatches} dispatches · ${x.created} new · ${x.updated} updated · ${x.lpns} LPN`); load(); }).catch(e => toast(e.message, true))}>Pull now</Btn>
        <Btn title="Reads the Bench tables once with the saved settings - nothing is changed" onClick={() => api<Json>('/integrations/dispatch-bench/test-sql', { method: 'POST' }).then(x => toast('Bench SQL OK - ' + x.databases.map((d: Json) => `${d.database} (${d.plant}): ${d.picklists} pick lists · ${d.picked} picked · ${d.pdi} PDI`).join(' | '))).catch(e => toast(e.message, true))}>Test SQL read</Btn>
      </div>}
    </div>
    <div className="card">
      <h2>Bench trips in AssetTrack</h2>
      <Table rows={trips} empty="No Bench trips yet" onRow={x => nav('picklists')} cols={[['Pick list', x => <b>{x.picklist_no}</b>], ['Bench dispatch', 'ext_ref'], ['Customer', 'customer_code'], ['Vehicle', 'vehicle_no'], ['LPN qty', 'part_qty'], ['Pallets scanned', 'scanned'], ['Status', x => statusBadge(x.status)], ['Challan', 'challan_no'], ['Remarks', 'remarks']]} />
    </div>
  </>;
}

export function GcsSettings({ me }: { me: Me }) {
  const [r, setR] = useState<Json>(null); const [c, setC] = useState<Json>({}); const [plants, setPlants] = useState<Json[]>([]); const [pf, setPf] = useState<Json>(null);
  const file = useRef<HTMLInputElement>(null); const edit = can(me, 'INTEGRATION_CONFIG');
  const load = () => api('/integrations/gcs-inbox').then(x => { setR(x); setC({ ...x.settings, gcs_password: '' }); }).catch(e => toast(e.message, true));
  useEffect(() => { load(); api<Json[]>('/plants').then(setPlants).catch(() => {}); }, []);
  if (!r) return <div className="empty">Loading…</div>;
  const st = r.status, pls: Json[] = r.plants ?? [];
  const save = () => api('/integrations/gcs-inbox', { method: 'POST', body: { ...c, gcs_port: +c.gcs_port || 21, gcs_interval_sec: +c.gcs_interval_sec || 60 } }).then(() => { toast('Saved'); load(); }).catch(e => toast(e.message, true));
  const savePlant = () => api('/integrations/gcs-inbox/plant', { method: 'POST', body: { ...pf, gcs_port: pf.gcs_port ? +pf.gcs_port : null } }).then(() => { toast('Saved FTP folder for ' + pf.plant); setPf(null); load(); }).catch(e => toast(e.message, true));
  const pull = (pl?: string) => api<Json>('/integrations/gcs-inbox/pull' + (pl ? '?plant=' + pl : ''), { method: 'POST' }).then(x => { toast(`${pl ? pl + ': ' : ''}Read ${x.files} file(s) · ${x.created} new · ${x.updated} updated`); load(); }).catch(e => toast(e.message, true));
  const upload = () => {
    const f = file.current?.files?.[0]; if (!f) { toast('Choose a GCS file', true); return; }
    const fd = new FormData(); fd.append('file', f); if (!me.plant) fd.append('plant', c.gcs_plant || '');
    api<Json>('/integrations/gcs-inbox/upload', { method: 'POST', body: fd }).then(x => toast(`${x.created} new · ${x.updated} updated · ${(x.gcs ?? []).join(', ')}`)).catch(e => toast(e.message, true));
  };
  return <>
    <div className="kpis">
      <Kpi l={`FTP read every ${r.settings.gcs_interval_sec} s`} v={r.settings.gcs_enabled ? 'ON' : 'OFF'} bad={!r.settings.gcs_enabled} />
      <Kpi l="Last successful read" v={fmt(st.last_ok) || '—'} />
      <Kpi l="Files (last read)" v={st.files ?? 0} />
      <Kpi l="Sheets new / updated" v={`${st.created ?? 0} / ${st.updated ?? 0}`} />
      <Kpi l="Errors" v={st.last_error ? 'ERROR' : 'OK'} d={st.last_error || 'no errors'} bad={!!st.last_error} />
    </div>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>GCS inbox - shared FTP server settings</h2>
      <div className="sub">After invoicing, the GCS data is dropped on this FTP folder (CSV, one row per GCS; JSON / TXT / PDF also accepted). AssetTrack reads it and opens a loading sheet (pick list GCS-&lt;plant&gt;-&lt;no&gt;) with vehicle, customer and invoice. At the vehicle the HHT scans pallets or part cards against it; "Finish loading" makes the challan and the GCS print with a signed QR, which the OUT gate scans.</div>
      <Form value={c} set={setC} locked={edit ? [] : Object.keys(c)} fields={[['gcs_enabled', 'Auto read ON', 'check'], ['gcs_host', 'FTP host'], ['gcs_port', 'Port', 'number'], ['gcs_user', 'User'], ['gcs_password', 'Password', 'password', undefined, 'Blank = keep the saved password'],
        ['gcs_tls', 'FTPS (TLS)', 'check'], ['gcs_folder', 'Folder'], ['gcs_pattern', 'File pattern (regex)'], ['gcs_done_folder', 'Move read files to', 'text', undefined, 'Blank = delete after reading'], ['gcs_interval_sec', 'Read every (seconds)', 'number'],
        ['gcs_plant', 'AIS plant', 'select', [['', '— select —'], ...plants.map(p => [p.code, `${p.code} ${p.name}`] as [string, string])]]]} />
      {edit && <div className="row" style={{ marginTop: 12 }}><button className="btn" onClick={save}>Save</button><Btn onClick={() => pull()}>Read FTP now</Btn></div>}
    </div>
    {pf && <div className="card" style={{ marginBottom: 16, border: '2px solid #818cf8' }}>
      <h2>FTP folder of plant {pf.plant}<span style={{ flex: 1 }} /><Btn onClick={() => setPf(null)}>Close</Btn></h2>
      <Form value={pf} set={setPf} fields={[['gcs_enabled', 'Read this plant', 'check'], ['gcs_folder', 'FTP folder of this plant', 'text', undefined, 'e.g. /GCS/CHN'], ['gcs_done_folder', 'Move read files to', 'text', undefined, 'Blank = delete'],
        ['gcs_host', 'Own FTP server', 'text', undefined, 'Blank = shared server above'], ['gcs_port', 'Port', 'number'], ['gcs_user', 'Own user', 'text', undefined, 'Blank = shared'], ['gcs_password', 'Own password', 'password', undefined, 'Blank = keep']]} />
      <div style={{ marginTop: 12 }}><button className="btn" onClick={savePlant}>Save plant folder</button></div>
    </div>}
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>FTP folder per plant</h2>
      <div className="sub">Each plant reads its own GCS folder. Server, user and password come from the shared settings unless a plant has its own. Plants switched on are read at the interval above.</div>
      <Table rows={pls} empty="No plant found - add the plant first (Admin › Masters › Plants)." cols={[['Plant', x => <b>{x.code} {x.name}</b>], ['Read', x => statusBadge(x.gcs_enabled ? 'ON' : 'OFF')], ['Folder', 'gcs_folder'], ['Done folder', 'gcs_done_folder'], ['Own server', x => x.gcs_host ? x.gcs_host + (x.gcs_port ? ':' + x.gcs_port : '') : 'shared'],
        ['Own login', x => x.gcs_user ? x.gcs_user + (x.has_password ? ' / ••••' : '') : 'shared'], ['Last read', x => fmt(x.status?.last_ok)], ['Files', x => x.status?.files ?? ''], ['New / upd.', x => x.status?.created != null ? `${x.status.created} / ${x.status.updated}` : ''], ['Error', x => x.status?.last_error ? <span className="err">{x.status.last_error}</span> : '']]}
        actions={edit ? x => <div className="acts"><Btn onClick={() => { setPf({ plant: x.code, gcs_enabled: !!x.gcs_enabled, gcs_folder: x.gcs_folder ?? '', gcs_done_folder: x.gcs_done_folder ?? '', gcs_host: x.gcs_host ?? '', gcs_port: x.gcs_port ?? '', gcs_user: x.gcs_user ?? '', gcs_password: '' }); scrollTo(0, 0); }}>Edit</Btn>{x.gcs_folder && <Btn onClick={() => pull(x.code)}>Read now</Btn>}</div> : undefined} />
    </div>
    <div className="card">
      <h2>Drop a GCS file by hand</h2>
      <div className="sub">For testing, or when FTP is down - same formats as the inbox.</div>
      <div className="row"><input type="file" ref={file} accept=".json,.csv,.txt,.pdf" /><button className="btn" onClick={upload}>Upload file now</button></div>
    </div>
  </>;
}
