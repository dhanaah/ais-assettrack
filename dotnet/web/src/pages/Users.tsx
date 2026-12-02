// Users: plant-wise list, roles, last login, lock status; add / edit / unlock. Same rules as the server (central admin creates users). Developed by RYZ Systems
import { useEffect, useState } from 'react';
import { api, Json, fmt } from '../api';
import type { Me } from '../App';
import { toast } from '../App';

const EMPTY = { user_id: '', full_name: '', plant_code: '', customer_code: '', extra_plants: '', roles: [] as string[], password: '', email: '', mobile: '', supervisor_allowed: false, active: true, notes: '', device_id: '' };

export default function Users({ me }: { me: Me }) {
  const [rows, setRows] = useState<Json[] | null>(null); const [err, setErr] = useState('');
  const [roles, setRoles] = useState<Json[]>([]); const [plants, setPlants] = useState<Json[]>([]);
  const [q, setQ] = useState(''); const [edit, setEdit] = useState<(typeof EMPTY & { _new: boolean; _perms?: string[] }) | null>(null);
  const central = !me.plant;

  const load = () => api<Json[]>('/users').then(r => { setRows(r); setErr(''); }).catch(e => setErr(e.message));
  useEffect(() => { load(); api('/roles').then(r => setRoles(r.roles)).catch(() => {}); api<Json[]>('/plants').then(setPlants).catch(() => {}); }, []);

  const locked = (u: Json) => u.locked_until && new Date(u.locked_until + (String(u.locked_until).endsWith('Z') ? '' : 'Z')) > new Date();
  const unlock = (u: Json) => api(`/users/${encodeURIComponent(u.user_id)}/unlock`, { method: 'POST' }).then(() => { toast(`${u.user_id} unlocked`); load(); }).catch(e => toast(e.message, true));
  const save = async () => {
    if (!edit) return;
    const { _new, _perms, ...b } = edit;
    try {
      await api('/users', { method: 'POST', body: { ...b, plant_code: b.plant_code || null, customer_code: b.customer_code || null, extra_plants: b.extra_plants || null, password: b.password || null, device_id: b.device_id || null, perms: _perms ?? null } });
      toast(`${b.user_id} saved${b.password ? ' - the user sets a new password at first sign-in' : ''}`); setEdit(null); load();
    } catch (e) { toast((e as Error).message, true); }
  };
  const list = (rows ?? []).filter(u => !q || [u.user_id, u.full_name, u.plant_code, u.customer_code, ...(u.roles ?? [])].join(' ').toLowerCase().includes(q.toLowerCase()));

  return <>
    <div className="card" style={{ marginBottom: 16 }}>
      <h2>Users</h2>
      <div className="sub">Plant-wise · roles and HHT access · 5 wrong passwords lock a user for 30 minutes</div>
      <div className="row">
        <label className="f">Find<input value={q} onChange={e => setQ(e.target.value)} placeholder="User, name, plant or role" style={{ minWidth: 240 }} /></label>
        {central && <button className="btn" onClick={() => setEdit({ ...EMPTY, _new: true })} title="Only the central admin can add users">+ Add user</button>}
      </div>
    </div>
    {edit && <div className="card" style={{ marginBottom: 16, border: '2px solid #818cf8' }}>
      <h2>{edit._new ? 'Add user' : 'Edit ' + edit.user_id}</h2>
      <div className="sub">{edit._perms ? 'This user has custom access - it is kept as it is.' : 'Access comes from the roles ticked below.'}</div>
      <div className="row">
        <label className="f">User ID<input value={edit.user_id} disabled={!edit._new} onChange={e => setEdit({ ...edit, user_id: e.target.value })} /></label>
        <label className="f">Name<input value={edit.full_name} onChange={e => setEdit({ ...edit, full_name: e.target.value })} /></label>
        <label className="f" title="Blank = all plants (central roles only)">Plant<select value={edit.plant_code} disabled={!central} onChange={e => setEdit({ ...edit, plant_code: e.target.value })}><option value="">All plants</option>{plants.map(p => <option key={p.code} value={p.code}>{p.code}</option>)}</select></label>
        <label className="f" title="Other plants this user may switch to, e.g. ASP;AAB">Extra plants<input value={edit.extra_plants} onChange={e => setEdit({ ...edit, extra_plants: e.target.value })} /></label>
        <label className="f" title="Only for customer staff using a customer HHT">Customer code<input value={edit.customer_code} onChange={e => setEdit({ ...edit, customer_code: e.target.value })} /></label>
        <label className="f" title={edit._new ? 'Required. The user changes it at first sign-in.' : 'Blank = keep. A new one must be changed at next sign-in.'}>{edit._new ? 'Password' : 'Reset password'}<input type="password" value={edit.password} onChange={e => setEdit({ ...edit, password: e.target.value })} /></label>
        <label className="f">Email<input value={edit.email} onChange={e => setEdit({ ...edit, email: e.target.value })} /></label>
        <label className="f">Mobile<input value={edit.mobile} onChange={e => setEdit({ ...edit, mobile: e.target.value })} /></label>
      </div>
      <div style={{ margin: '12px 0 6px' }} className="small muted">Roles</div>
      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 8 }}>{roles.map(r => <label key={r.code} className="b grey" style={{ cursor: 'pointer', fontWeight: 500, padding: '4px 10px', background: edit.roles.includes(r.code) ? '#dbeafe' : undefined }} title={`${r.name} · ${r.scope === 'ALL' ? 'all plants' : 'one plant'} · ${r.perms.length} permissions`}>
        <input type="checkbox" style={{ minWidth: 0, marginRight: 6 }} checked={edit.roles.includes(r.code)} onChange={e => setEdit({ ...edit, roles: e.target.checked ? [...edit.roles, r.code] : edit.roles.filter(x => x !== r.code) })} />{r.code}</label>)}</div>
      <div className="row" style={{ marginTop: 12 }}>
        <label className="small" style={{ display: 'flex', gap: 6, alignItems: 'center' }} title="May approve supervisor steps with a PIN on the HHT"><input type="checkbox" style={{ minWidth: 0 }} checked={edit.supervisor_allowed} onChange={e => setEdit({ ...edit, supervisor_allowed: e.target.checked })} />Supervisor</label>
        <label className="small" style={{ display: 'flex', gap: 6, alignItems: 'center' }}><input type="checkbox" style={{ minWidth: 0 }} checked={edit.active} onChange={e => setEdit({ ...edit, active: e.target.checked })} />Active</label>
        <div style={{ flex: 1 }} />
        <button className="btn ghost" onClick={() => setEdit(null)}>Cancel</button>
        <button className="btn" onClick={save} disabled={!edit.user_id || !edit.full_name || edit.roles.length === 0}>Save user</button>
      </div>
    </div>}
    <div className="card">
      {err ? <div className="err">{err}</div> : !rows ? <div className="empty">Loading…</div> : <div style={{ overflowX: 'auto' }}><table>
        <thead><tr><th>User</th><th>Name</th><th>Plant</th><th>Customer</th><th>Roles</th><th>Last login</th><th>Status</th><th></th></tr></thead>
        <tbody>{list.map(u => <tr key={u.user_id}>
          <td><b>{u.user_id}</b></td><td>{u.full_name}</td><td>{u.plant_code ?? 'ALL'}{u.extra_plants ? <span className="muted small"> +{u.extra_plants}</span> : null}</td><td>{u.customer_code}</td>
          <td>{(u.roles ?? []).map((r: string) => <span key={r} className={'b ' + (r.includes('ADMIN') ? 'violet' : 'blue')} style={{ marginRight: 4 }}>{r}</span>)}{u.custom_access && <span className="b amber" title="Access set per user, not from roles">custom</span>}</td>
          <td>{fmt(u.last_login)}</td>
          <td>{!u.active ? <span className="b grey">Inactive</span> : locked(u) ? <span className="b amber" title={'Locked until ' + fmt(u.locked_until)}>Locked</span> : u.must_change_pw ? <span className="b amber" title="Must set a new password at next sign-in">New password</span> : <span className="b green">Active</span>}</td>
          <td style={{ whiteSpace: 'nowrap' }}>
            {locked(u) && <button className="btn ghost" onClick={() => unlock(u)}>Unlock</button>}{' '}
            {central && <button className="btn ghost" onClick={() => setEdit({ ...EMPTY, ...pick(u), _new: false, _perms: u.custom_access ? u.perms : undefined })}>Edit</button>}
          </td></tr>)}</tbody>
      </table>{list.length === 0 && <div className="empty">No users match</div>}</div>}
    </div>
  </>;
}

const pick = (u: Json) => ({ user_id: u.user_id, full_name: u.full_name ?? '', plant_code: u.plant_code ?? '', customer_code: u.customer_code ?? '', extra_plants: u.extra_plants ?? '', roles: u.roles ?? [], password: '',
  email: u.email ?? '', mobile: u.mobile ?? '', supervisor_allowed: !!u.supervisor_allowed, active: u.active !== false, notes: u.notes ?? '', device_id: u.device_id ?? '' });   // device_id kept: the server saves exactly what is sent
