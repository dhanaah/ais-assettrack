// Setup (open from the login screen and from Settings): 1. Server  2. Printer  3. Vehicles.
// Server: scan the server QR (web page /hht-setup or tray "HHT setup QR") - every address in it is tried and the ones
// that answer are kept, fastest first - or type a name / IP. Developed by DT
import React, { useEffect, useState } from 'react';
import { View, Text, TextInput, TouchableOpacity, ActivityIndicator } from 'react-native';
import { Ionicons } from '@expo/vector-icons';
import { S, C, Btn, Page, Header, Screen, Segmented, useToast, Toast, Footer, CameraScanner } from '../ui/kit';
import { api, setServer, getServer } from '../lib/api';
import { PrinterCard } from './Misc';
import { allVehicles, addVehicle, removeVehicle, localVehicles, cleanVeh } from '../lib/vehicles';
import { kv } from '../lib/db';
import { scannerAvailable, deviceName, startScanner, setupZebra, onHardwareScan, PRESETS, STATUS } from '../lib/scanner';

const B64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
function b64(s) { s = s.replace(/-/g, '+').replace(/_/g, '/').replace(/[^A-Za-z0-9+/]/g, ''); let o = '', b = 0, n = 0; for (const ch of s) { b = (b << 6) | B64.indexOf(ch); n += 6; if (n >= 8) { n -= 8; o += String.fromCharCode((b >> n) & 255); } } return o; }
/** AISSRV1|<base64 json {a:[addresses], ports:[...]}> from the server's setup page. */
export function parseServerQr(t) {
  t = String(t || '').trim(); if (!t.startsWith('AISSRV1|')) return null;
  try { const j = JSON.parse(b64(t.slice(8))); return j && Array.isArray(j.a) && j.a.length ? j : null; } catch (e) { return null; }
}
async function probe(base, ms = 3500) {
  const ctl = new AbortController(); const t = setTimeout(() => ctl.abort(), ms); const t0 = Date.now();
  try { const r = await fetch(base + '/api/v1/health', { signal: ctl.signal }); const j = await r.json(); return r.ok && j.version ? { base, ms: Date.now() - t0, version: j.version } : null; }
  catch (e) { return null; } finally { clearTimeout(t); }
}
/** Try every address x port at once; returns the ones that answered, fastest first. */
export async function probeAll(addresses, ports = [80, 8101, 8001, 8002, 8003]) {
  const bases = []; addresses.forEach((a) => ports.forEach((p) => bases.push(`http://${a}${p === 80 ? '' : ':' + p}`)));
  return (await Promise.all(bases.map((b) => probe(b)))).filter(Boolean).sort((x, y) => x.ms - y.ms);
}

export function ServerCard({ toast, onSaved }) {
  // the server address is never shown (only Online / Offline); it can be typed once under "Enter manually"
  const [srv, setSrv] = useState(''); const [manual, setManual] = useState(false); const [test, setTest] = useState(null); const [cam, setCam] = useState(false); const [busy, setBusy] = useState(false);
  useEffect(() => { (async () => { if (!getServer()) return setTest({ ok: false, text: 'Not set - scan the server QR' }); try { await api('/health', { auth: false, timeout: 6000 }); setTest({ ok: true, text: 'Online' }); } catch (e) { setTest({ ok: false, text: 'Offline' }); } })(); }, []);
  const runTest = async () => {
    if (!srv.trim()) return toast('Type the server name or IP first', 'warn');
    setTest({ busy: true });
    try { await setServer(srv.trim()); await api('/health', { auth: false, timeout: 8000 }); setTest({ ok: true, text: 'Online - server saved' }); setSrv(''); setManual(false); onSaved && onSaved(); }
    catch (e) { setTest({ ok: false, text: e.offline ? 'Offline - no answer. Same Wi-Fi as the server? Try Scan server QR.' : e.message }); }
  };
  const onQr = async (code) => {
    setCam(false); const j = parseServerQr(code);
    if (!j) return toast('Not an AssetTrack server QR - tray icon › HHT setup QR on the server PC', 'err');
    setBusy(true); setTest({ busy: true });
    try {
      const ok = await probeAll(j.a, j.ports || [80, 8101, 8001, 8002, 8003]);
      const hosts = []; ok.forEach((o) => { const h = o.base.replace(/^https?:\/\//, '').replace(/:\d+$/, ''); if (!hosts.includes(h)) hosts.push(h); });
      j.a.filter((a) => /[a-z]/i.test(a) && a.includes('.') && !hosts.includes(a)).forEach((a) => hosts.push(a));   // domain name kept as a backup
      await setServer(hosts.join(', ') || j.a.join(', '));
      if (!ok.length) { setTest({ ok: false, text: 'Offline - the server did not answer. Connect the HHT to the same network as the server.' }); return; }
      setTest({ ok: true, text: 'Online - server set from QR' }); toast('Server set from QR', 'done'); onSaved && onSaved();
    } finally { setBusy(false); }
  };
  return (<View style={S.card}><Text style={S.h2}>1. Server</Text>
    {test && !test.busy ? <View style={[S.row, { marginBottom: 6 }]}><View style={{ width: 12, height: 12, borderRadius: 6, backgroundColor: test.ok ? '#16a34a' : '#dc2626' }} /><Text style={[S.body, { color: test.ok ? C.ok : C.warn, fontWeight: '700', flex: 1 }]}>{test.text}</Text></View> : test?.busy ? <ActivityIndicator color={C.accent} /> : null}
    <Btn title="Scan server QR" icon="qr-code-outline" busy={busy} onPress={() => setCam(true)} />
    <Text style={[S.mute, { marginTop: 4 }]}>On the server PC: tray icon › "HHT setup QR".</Text>
    {manual ? <View style={[S.row, { marginTop: 10 }]}><TextInput style={[S.input, { flex: 1, marginBottom: 0 }]} value={srv} onChangeText={setSrv} autoCapitalize="none" autoCorrect={false} secureTextEntry placeholder="server name or IP" />
      <TouchableOpacity onPress={runTest} style={[S.btnS, { marginTop: 0, paddingHorizontal: 12, minHeight: 46, justifyContent: 'center' }]}><Text style={S.btnSText}>Save & test</Text></TouchableOpacity></View>
      : <TouchableOpacity onPress={() => setManual(true)}><Text style={[S.mute, { marginTop: 10, textDecorationLine: 'underline' }]}>Enter manually (IT / admin)</Text></TouchableOpacity>}
    <CameraScanner visible={cam} onClose={() => setCam(false)} onScan={onQr} /></View>);
}

export function VehiclesCard({ toast }) {
  const [list, setList] = useState([]); const [mine, setMine] = useState([]); const [v, setV] = useState('');
  const load = async () => { setList(await allVehicles()); setMine(await localVehicles()); };
  useEffect(() => { load(); }, []);
  return (<View style={S.card}><Text style={S.h2}>3. Vehicles</Text>
    <Text style={S.mute}>Picked from this list on the return slip - also without network. AIS vehicles come from the server (recent loads, transporters); add others here.</Text>
    <View style={[S.row, { marginTop: 8 }]}><TextInput style={[S.input, { flex: 1, marginBottom: 0 }]} value={v} onChangeText={(t) => setV(t.toUpperCase())} autoCapitalize="characters" placeholder="TN09AB1234" />
      <TouchableOpacity onPress={async () => { if (!cleanVeh(v)) return; await addVehicle(v); setV(''); await load(); toast && toast('Vehicle added', 'done'); }} style={[S.btnS, { marginTop: 0, paddingHorizontal: 14, minHeight: 46, justifyContent: 'center' }]}><Text style={S.btnSText}>Add</Text></TouchableOpacity></View>
    <View style={{ flexDirection: 'row', flexWrap: 'wrap', gap: 6, marginTop: 8 }}>{list.slice(0, 60).map((x) => <View key={x} style={{ flexDirection: 'row', alignItems: 'center', gap: 4, paddingHorizontal: 9, paddingVertical: 5, borderRadius: 9, borderWidth: 1, borderColor: C.line }}>
      <Text style={{ fontWeight: '700', color: C.fg, fontSize: 12.5 }}>{x}</Text>{mine.includes(x) ? <TouchableOpacity onPress={async () => { await removeVehicle(x); await load(); }} hitSlop={{ top: 8, bottom: 8, left: 8, right: 8 }}><Ionicons name="close-circle" size={16} color={C.mute} /></TouchableOpacity> : null}</View>)}</View>
    <Text style={[S.mute, { marginTop: 6 }]}>{list.length} vehicle(s){list.length > 60 ? ' - first 60 shown' : ''}</Text></View>);
}

/** Scanner: the device's own scanner sends barcodes to the app (no keyboard). Zebra is set up automatically. */
export function ScannerCard({ toast }) {
  const [last, setLast] = useState(null); const [act, setAct] = useState(''); const [key, setKey] = useState(''); const hw = scannerAvailable();
  useEffect(() => { kv.get('scanner_custom').then((c) => { if (c) { setAct(c.action || ''); setKey(c.key || ''); } }); return onHardwareScan((code) => setLast({ code, at: new Date() })); }, []);
  return (<View style={S.card}><Text style={S.h2}>4. Scanner</Text>
    <View style={[S.row, { marginBottom: 6 }]}><View style={{ width: 12, height: 12, borderRadius: 6, backgroundColor: hw ? '#16a34a' : '#dc2626' }} /><Text style={[S.body, { fontWeight: '700', flex: 1 }]}>{hw ? `Scanner module ready · ${deviceName()}` : 'No scanner module in this app build'}</Text></View>
    <Text style={S.mute}>Scan fields take codes only from the device scanner (trigger) or the camera - there is no keyboard. Zebra DataWedge is set up automatically{STATUS.zebra ? ' (done on this HHT)' : ''}. Urovo, Newland, iData and Chainway work as they come.</Text>
    <View style={[S.card, { marginTop: 10, borderWidth: 2, borderColor: last ? C.ok : C.line }]}><Text style={S.mute}>Test: press the scanner trigger on any barcode</Text><Text style={[S.big, { fontSize: 18 }]}>{last ? last.code : '—'}</Text>{last ? <Text style={S.mute}>read {last.at.toTimeString().slice(0, 8)}</Text> : null}</View>
    <Btn title="Set up Zebra scanner again" secondary icon="refresh" onPress={() => { const ok = setupZebra(); toast(ok ? 'Zebra DataWedge profile "AIS AssetTrack" set' : 'Not available on this device', ok ? 'done' : 'warn'); }} />
    <Text style={[S.mute, { marginTop: 12 }]}>Other brand (IT): the broadcast action and data key set in the device's scanner settings</Text>
    <TextInput style={S.input} value={act} onChangeText={setAct} autoCapitalize="none" autoCorrect={false} placeholder="Broadcast action, e.g. com.vendor.SCAN" />
    <TextInput style={S.input} value={key} onChangeText={setKey} autoCapitalize="none" autoCorrect={false} placeholder="Data key, e.g. barcode_data" />
    <Btn title="Save scanner settings" secondary icon="save-outline" onPress={async () => { await kv.set('scanner_custom', act.trim() ? { action: act.trim(), key: key.trim() } : null); await startScanner(); toast('Scanner settings saved', 'done'); }} />
    <Text style={[S.mute, { marginTop: 6, fontSize: 11 }]}>Built-in: {PRESETS.map((x) => x.id).join(' · ')}</Text>
  </View>);
}

/** Setup screen (before login too). */
export default function Setup({ onBack, customer, initial }) {
  const [msg, toast] = useToast(); const [tab, setTab] = useState(initial || (customer ? 'printer' : 'server'));
  const tabs = customer ? [['printer', '2. Printer'], ['vehicles', '3. Vehicles'], ['scanner', '4. Scanner']] : [['server', '1. Server'], ['printer', '2. Printer'], ['vehicles', '3. Vehicles'], ['scanner', '4. Scanner']];
  return (<Screen><Header title="Setup" sub="Server · Printer · Vehicles · Scanner" onBack={onBack} /><Page>
    <Segmented options={tabs} value={tab} onChange={setTab} />
    {tab === 'server' ? <ServerCard toast={toast} /> : tab === 'printer' ? <PrinterCard toast={toast} /> : tab === 'scanner' ? <ScannerCard toast={toast} /> : <VehiclesCard toast={toast} />}
    <Footer /></Page><Toast msg={msg} /></Screen>);
}
