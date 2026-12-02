// Calls the same /api/v1 as the HHT and the current console. Sign-in token is shared with the current console (localStorage 'tok').
export const API = '/api/v1';
export type Json = any; // eslint-disable-line @typescript-eslint/no-explicit-any

export class ApiError extends Error { constructor(public status: number, msg: string) { super(msg); } }

let onLogout: () => void = () => {};
export const setLogoutHandler = (f: () => void) => { onLogout = f; };
export const token = () => { try { return localStorage.getItem('tok'); } catch { return null; } };
export const setToken = (t: string | null) => { try { if (t) localStorage.setItem('tok', t); else localStorage.removeItem('tok'); } catch { /* private window */ } };

export async function api<T = Json>(path: string, opt: { method?: string; body?: unknown } = {}): Promise<T> {
  const h: Record<string, string> = { 'X-Device-Id': 'WEB-' + (navigator.userAgent.match(/(Chrome|Edg|Firefox)\/\d+/)?.[0] ?? 'Browser').replace('/', '') };
  const t = token(); if (t) h.Authorization = 'Bearer ' + t;
  const form = opt.body instanceof FormData;
  if (opt.body !== undefined && !form) h['Content-Type'] = 'application/json';
  let r: Response;
  try { r = await fetch(API + path, { method: opt.method ?? 'GET', headers: h, body: opt.body === undefined ? undefined : form ? (opt.body as FormData) : JSON.stringify(opt.body) }); }
  catch { throw new ApiError(0, 'Server not reachable - check the network and try again'); }
  const txt = await r.text(); let j: Json = null; try { j = txt ? JSON.parse(txt) : null; } catch { j = { detail: txt }; }
  if (r.status === 401 && t) { setToken(null); onLogout(); }
  if (!r.ok) throw new ApiError(r.status, (typeof j?.detail === 'string' ? j.detail : JSON.stringify(j?.detail)) || r.statusText);
  return j as T;
}

const MON = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
/** Same display as the current console: 02-Dec-26 14:05 (times as stored by the server). */
export function fmt(d?: string | null, withYear = true) {
  if (!d) return '';
  const m = String(d).match(/^(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2}))?/); if (!m) return String(d);
  return `${m[3]}-${MON[+m[2] - 1]}${withYear ? '-' + m[1].slice(2) : ''}` + (m[4] ? ` ${m[4]}:${m[5]}` : '');
}
export const time = (d?: string | null) => (String(d ?? '').match(/[T ](\d{2}:\d{2})/)?.[1] ?? '');
export const daysSince = (d?: string | null) => d ? Math.max(0, Math.floor((Date.now() - new Date(String(d).slice(0, 10)).getTime()) / 86400000)) : 0;
export const n = (v: unknown) => (typeof v === 'number' ? v : Number(v ?? 0)).toLocaleString('en-IN');

/** Opens a print / PDF / Excel link with a 2-minute ticket - the sign-in token never goes in a link. */
export async function openT(url: string, newTab = true) {
  const w = newTab ? window.open('about:blank') : null;
  try {
    const t = await api<Json>('/auth/ticket', { method: 'POST' });
    const u = url + (url.includes('?') ? '&' : '?') + 'tok=' + encodeURIComponent(t.ticket);
    if (w) w.location.href = u; else location.href = u;
  } catch (e) { w?.close(); throw e; }
}
/** Image / file behind the sign-in (e.g. return slip document photos) as an object URL. */
export async function blobUrl(path: string) {
  const r = await fetch(API + path, { headers: { Authorization: 'Bearer ' + (token() ?? '') } });
  if (!r.ok) throw new ApiError(r.status, r.statusText);
  return URL.createObjectURL(await r.blob());
}
