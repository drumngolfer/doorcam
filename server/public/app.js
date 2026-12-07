'use strict';
const $ = (s, el = document) => el.querySelector(s);
const inApp = typeof window.DoorCamApp !== 'undefined';
let clips = [];
let filter = '';
let status = null;
let current = null; // clip open in the player
let pendingOpen = null; // clip id requested via #clip= while still recording

async function api(path, opts = {}) {
  const r = await fetch(path, { credentials: 'same-origin', ...opts, headers: { 'Content-Type': 'application/json', ...(opts.headers || {}) } });
  if (r.status === 401) { location.href = '/login.html'; throw new Error('unauthorized'); }
  const data = await r.json().catch(() => ({}));
  if (!r.ok) throw new Error(data.error || r.statusText);
  return data;
}

function toast(msg, ms = 3500) {
  const t = document.createElement('div');
  t.className = 'toast';
  t.textContent = msg;
  document.body.appendChild(t);
  setTimeout(() => t.remove(), ms);
}

const kindLabel = { ding: 'Ring', motion: 'Motion', manual: 'Manual' };
const fmtTime = (iso) => new Date(iso).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
function dayLabel(iso) {
  const d = new Date(iso);
  const today = new Date(); today.setHours(0, 0, 0, 0);
  const that = new Date(d); that.setHours(0, 0, 0, 0);
  const diff = Math.round((today - that) / 86400000);
  if (diff === 0) return 'Today';
  if (diff === 1) return 'Yesterday';
  return d.toLocaleDateString([], { weekday: 'long', month: 'short', day: 'numeric' });
}
const fmtBytes = (b) => (b > 1e9 ? (b / 1e9).toFixed(1) + ' GB' : (b / 1e6).toFixed(0) + ' MB');
const esc = (s) => String(s ?? '').replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));

// ---------- status / cameras ----------
async function loadStatus() {
  try {
    status = await api('/api/status');
  } catch { $('#statusDot').className = 'dot bad'; return; }
  // Phone app older than the one on the recorder? (only inside the Android app)
  try {
    const mine = inApp && window.DoorCamApp.appVersion ? Number(window.DoorCamApp.appVersion()) : 0;
    $('#appUpdate').hidden = !(mine && status.apk && status.apk.versionCode > mine);
  } catch { $('#appUpdate').hidden = true; }
  const st = status.ring.state;
  $('#statusDot').className = 'dot ' + (st === 'connected' ? 'ok' : st === 'starting' ? 'warn' : 'bad');
  $('#statusDot').title = st + (status.ring.lastError ? ': ' + status.ring.lastError : '');
  const cams = $('#cams');
  if (st !== 'connected') {
    cams.innerHTML = `<div class="cam" style="padding:6px 12px;color:var(--danger)">${esc(status.ring.lastError || 'Connecting to Ring…')}</div>`;
    return;
  }
  cams.innerHTML = status.cameras.map((c) => `
    <div class="cam">
      <span>${esc(c.name)}</span>
      ${c.battery != null ? `<span class="bat">${c.battery}%</span>` : ''}
      ${c.offline ? '<span style="color:var(--danger)">offline</span>' : ''}
      <button data-live="${esc(c.id)}">Live</button>
      <button data-rec="${esc(c.id)}">${status.recording.some((id) => id.endsWith('-' + c.id)) ? '<span class="rec">● Rec</span>' : 'Record'}</button>
    </div>`).join('');
}

// ---------- clip list ----------
async function loadClips(append = false) {
  const before = append && clips.length ? clips[clips.length - 1].startedAt : '';
  const q = new URLSearchParams({ limit: '60', filter, ...(before ? { before } : {}) });
  const page = await api('/api/clips?' + q);
  clips = append ? clips.concat(page) : page;
  render(page.length === 60);
}

function clipCard(c) {
  const thumb = c.thumb ? `style="background-image:url('/media/thumbs/${encodeURIComponent(c.thumb)}')"` : '';
  const inner = c.status === 'recording' ? '<span class="rec">● Recording…</span>' : c.thumb ? '' : 'No preview';
  return `<div class="clip" data-id="${esc(c.id)}">
    <div class="thumb" ${thumb}>${inner}</div>
    ${c.duration ? `<span class="dur">${Math.round(c.duration)}s</span>` : ''}
    ${c.starred ? '<span class="star"><svg viewBox="0 0 24 24"><path d="M12 2l3.1 6.3 6.9 1-5 4.9 1.2 6.8L12 17.8 5.8 21l1.2-6.8-5-4.9 6.9-1z"/></svg></span>' : ''}
    <div class="meta"><span class="time">${fmtTime(c.startedAt)}</span><span class="sub">${esc(c.cameraName)}</span><span class="badge ${c.kind}">${kindLabel[c.kind] || c.kind}</span></div>
  </div>`;
}

function render(hasMore) {
  const list = $('#list');
  if (!clips.length) {
    list.innerHTML = `<div class="empty">No ${filter ? (filter === 'starred' ? 'starred ' : kindLabel[filter].toLowerCase() + ' ') : ''}clips yet.<br>They appear here when someone rings or motion is detected.</div>`;
    return;
  }
  let html = '';
  let day = null;
  for (const c of clips) {
    const d = dayLabel(c.startedAt);
    if (d !== day) { if (day !== null) html += '</div>'; html += `<div class="day">${d}</div><div class="grid">`; day = d; }
    html += clipCard(c);
  }
  html += '</div>';
  if (hasMore) html += '<button class="more" id="moreBtn">Load older clips</button>';
  list.innerHTML = html;
}

// ---------- player ----------
function openSheet(id) { $('#' + id).classList.add('open'); }
function closeSheet(id) {
  $('#' + id).classList.remove('open');
  if (id === 'player') { $('#pVideo').pause(); $('#pVideo').removeAttribute('src'); $('#pVideo').load(); current = null; if (location.hash) history.replaceState(null, '', location.pathname); }
  if (id === 'live') stopLive();
}

async function openClip(id) {
  let c = clips.find((x) => x.id === id);
  if (!c) { try { c = await api('/api/clips/' + encodeURIComponent(id)); } catch { toast('That clip is no longer available'); return; } }
  if (c.status === 'recording') { pendingOpen = id; toast('Still recording — it will open when ready'); return; }
  current = c;
  const v = $('#pVideo');
  v.src = '/media/clip/' + encodeURIComponent(c.id) + '.mp4';
  v.play().catch(() => {});
  $('#pTitle').innerHTML = `${kindLabel[c.kind] || c.kind} · ${fmtTime(c.startedAt)}<small>${esc(c.cameraName)} · ${dayLabel(c.startedAt)}${c.duration ? ' · ' + Math.round(c.duration) + 's' : ''}</small>`;
  $('#pStar').textContent = c.starred ? '★ Kept' : '☆ Keep';
  $('#pDownload').href = v.src;
  $('#pDownload').setAttribute('download', c.id + '.mp4');
  const i = clips.findIndex((x) => x.id === c.id);
  $('#pPrev').disabled = i <= 0;
  $('#pNext').disabled = i < 0 || i >= clips.length - 1;
  openSheet('player');
}

function step(dir) {
  const i = clips.findIndex((x) => x.id === current?.id);
  const n = clips[i + dir];
  if (n && n.status !== 'recording') openClip(n.id);
}

// ---------- live view ----------
let liveState = null;
async function startLive(camId) {
  const cam = status?.cameras.find((c) => c.id === camId);
  $('#lTitle').textContent = 'Live · ' + (cam?.name || '');
  $('#lStatus').textContent = 'Waking the doorbell…';
  const v = $('#lVideo');
  v.muted = true;
  $('#lUnmute').textContent = 'Unmute';
  openSheet('live');
  liveState = { camId };
  try {
    await startWebrtc(camId, v);
  } catch (e) {
    console.warn('webrtc failed, trying HLS', e);
    if (!liveState) return;
    $('#lStatus').textContent = 'Connecting through the recorder…';
    try { await startHls(camId, v); } catch (e2) { $('#lStatus').textContent = 'Live view failed: ' + e2.message; return; }
  }
}

async function startWebrtc(camId, v) {
  const pc = new RTCPeerConnection({ iceServers: [{ urls: ['stun:stun.l.google.com:19302', 'stun:stun1.l.google.com:19302'] }] });
  liveState.pc = pc;
  pc.addTransceiver('video', { direction: 'recvonly' });
  pc.addTransceiver('audio', { direction: 'recvonly' });
  const stream = new MediaStream();
  pc.ontrack = (e) => { stream.addTrack(e.track); v.srcObject = stream; v.play().catch(() => {}); };
  await pc.setLocalDescription(await pc.createOffer());
  await new Promise((res) => {
    if (pc.iceGatheringState === 'complete') return res();
    const t = setTimeout(res, 3000);
    pc.onicegatheringstatechange = () => { if (pc.iceGatheringState === 'complete') { clearTimeout(t); res(); } };
  });
  const r = await api(`/api/live/${encodeURIComponent(camId)}/webrtc`, { method: 'POST', body: JSON.stringify({ sdp: pc.localDescription.sdp }) });
  if (!liveState) { api(`/api/live/session/${r.id}/end`, { method: 'POST' }).catch(() => {}); pc.close(); return; }
  liveState.sessionId = r.id;
  await pc.setRemoteDescription({ type: 'answer', sdp: r.sdp });
  await new Promise((res, rej) => {
    const t = setTimeout(() => rej(new Error('no video')), 15000);
    v.onplaying = () => { clearTimeout(t); res(); };
  });
  countdown(r.maxSeconds);
}

async function startHls(camId, v) {
  if (liveState?.pc) { liveState.pc.close(); liveState.pc = null; }
  if (liveState?.sessionId) { api(`/api/live/session/${liveState.sessionId}/end`, { method: 'POST' }).catch(() => {}); liveState.sessionId = null; }
  const r = await api(`/api/live/${encodeURIComponent(camId)}/hls`, { method: 'POST' });
  if (!liveState) return;
  liveState.hls = true;
  v.srcObject = null;
  if (window.Hls === undefined && !v.canPlayType('application/vnd.apple.mpegurl')) {
    await new Promise((res, rej) => { const s = document.createElement('script'); s.src = '/vendor/hls.js'; s.onload = res; s.onerror = rej; document.head.appendChild(s); });
  }
  if (window.Hls && window.Hls.isSupported()) {
    const h = new window.Hls({ liveSyncDurationCount: 2 });
    liveState.hlsPlayer = h;
    h.loadSource(r.url);
    h.attachMedia(v);
  } else {
    v.src = r.url;
  }
  v.play().catch(() => {});
  countdown(r.maxSeconds);
}

function countdown(secs) {
  const end = Date.now() + secs * 1000;
  clearInterval(liveState?.timer);
  if (!liveState) return;
  liveState.timer = setInterval(() => {
    const left = Math.round((end - Date.now()) / 1000);
    if (left <= 0) { $('#lStatus').textContent = 'Live view ended (time limit saves battery)'; stopLive(false); return; }
    $('#lStatus').textContent = `Live · ${liveState.hls ? 'via recorder' : 'direct'} · stops in ${left}s`;
  }, 1000);
}

function stopLive(clearVideo = true) {
  const s = liveState;
  liveState = null;
  if (!s) return;
  clearInterval(s.timer);
  s.pc?.close();
  s.hlsPlayer?.destroy();
  if (s.sessionId) api(`/api/live/session/${s.sessionId}/end`, { method: 'POST' }).catch(() => {});
  if (s.hls) api(`/api/live/${encodeURIComponent(s.camId)}/hls/stop`, { method: 'POST' }).catch(() => {});
  const v = $('#lVideo');
  if (clearVideo) { v.pause(); v.srcObject = null; v.removeAttribute('src'); v.load(); }
}

// ---------- settings ----------
async function openSettings() {
  await loadStatus();
  const cfg = status?.config || {};
  for (const el of document.querySelectorAll('#settings [data-k]')) {
    if (el.type === 'checkbox') el.checked = !!cfg[el.dataset.k];
    else el.value = cfg[el.dataset.k];
  }
  const s = status?.clips || {};
  const d = status?.disk;
  $('#sStorage').textContent = `${s.count || 0} clips (${s.starred || 0} kept), ${fmtBytes(s.bytes || 0)} used` + (d ? ` · ${fmtBytes(d.freeBytes)} free on disk` : '') + (status?.clipsDir ? `\nSaved in: ${status.clipsDir}` : '');
  $('#sStorage').style.whiteSpace = 'pre-line';
  $('#sDir').value = status?.storage?.clipsDir === status?.storage?.defaultDir ? '' : (status?.storage?.clipsDir || '');
  $('#sDir').placeholder = status?.storage?.defaultDir || '';
  showMoveState(status?.storage?.move);
  $('#sInfo').textContent = `Recorder: ${status?.host || '?'} · ${status?.source === 'demo' ? 'DEMO MODE' : 'Ring ' + (status?.ring.state || '?')}`;
  $('#sApp').hidden = !inApp;
  $('#sApk').hidden = inApp || !status?.apk;
  $('#sPair').hidden = inApp;
  openSheet('settings');
  if (!inApp) showPairing().catch((e) => { $('#sPairInfo').textContent = 'Could not make pairing code: ' + e.message; });
}

async function showPairing() {
  const pair = await api('/api/pair');
  if (!window.qrcode) {
    await new Promise((res, rej) => { const s = document.createElement('script'); s.src = '/vendor/qrcode.js'; s.onload = res; s.onerror = rej; document.head.appendChild(s); });
  }
  // 'L' error correction = fewer, bigger squares; margin 4 = the white border phone cameras need
  const qr = window.qrcode(0, 'L');
  qr.addData(pair.link);
  qr.make();
  const svg = qr.createSvgTag({ cellSize: 10, margin: 4, scalable: true });
  $('#sQr').innerHTML = svg;
  $('#qrBig .qr').innerHTML = svg;
}

function showBigQr() {
  if (!$('#qrBig .qr').innerHTML) return;
  openSheet('qrBig');
  $('#sPairInfo').innerHTML = `Home address: <b>${esc(pair.home || 'not found')}</b><br>Away (Tailscale): <b>${esc(pair.remote || 'Tailscale not running on the recorder')}</b>`;
}

function showMoveState(mv) {
  if (!mv) return;
  if (mv.moving) $('#sDirMsg').textContent = `Moving recordings… ${mv.done} / ${mv.total}`;
  else if (mv.total) $('#sDirMsg').textContent = `Moved ${mv.done} of ${mv.total} recordings` + (mv.failed ? ` (${mv.failed} couldn't be moved)` : '');
}

async function changeFolder() {
  const btn = $('#sDirSave');
  btn.disabled = true;
  $('#sDirMsg').textContent = 'Checking folder…';
  try {
    const r = await api('/api/storage', { method: 'POST', body: JSON.stringify({ clipsDir: $('#sDir').value, move: $('#sMove').checked }) });
    $('#sDirMsg').textContent = 'New recordings will be saved in ' + r.clipsDir;
    toast('Recordings folder changed');
    // follow a background move until it finishes
    const poll = setInterval(async () => {
      const s = await api('/api/storage').catch(() => null);
      if (!s || !$('#settings').classList.contains('open')) return clearInterval(poll);
      showMoveState(s.move);
      if (!s.move.moving) clearInterval(poll);
    }, 1500);
  } catch (e) {
    $('#sDirMsg').textContent = e.message;
  } finally {
    btn.disabled = false;
  }
}

async function saveSettings() {
  const patch = {};
  for (const el of document.querySelectorAll('#settings [data-k]')) patch[el.dataset.k] = el.type === 'checkbox' ? el.checked : Number(el.value);
  try { await api('/api/config', { method: 'PUT', body: JSON.stringify(patch) }); toast('Saved'); closeSheet('settings'); }
  catch (e) { toast('Save failed: ' + e.message); }
}

// ---------- live updates ----------
function connectEvents() {
  const es = new EventSource('/api/events');
  es.addEventListener('clip_started', (e) => {
    const c = JSON.parse(e.data);
    if (!filter || filter === c.kind) { clips.unshift(c); render(); }
    loadStatus();
  });
  es.addEventListener('clip_ready', (e) => {
    const c = JSON.parse(e.data);
    const i = clips.findIndex((x) => x.id === c.id);
    if (i >= 0) clips[i] = c; else if (!filter || filter === c.kind) clips.unshift(c);
    render();
    loadStatus();
    if (pendingOpen === c.id) { pendingOpen = null; openClip(c.id); }
  });
  es.addEventListener('clip_failed', (e) => {
    const { id } = JSON.parse(e.data);
    clips = clips.filter((x) => x.id !== id);
    render();
    loadStatus();
  });
  es.addEventListener('doorbell', (e) => {
    const d = JSON.parse(e.data);
    if (!inApp) toast(d.kind === 'ding' ? `🔔 Someone rang ${d.cameraName}` : `Motion at ${d.cameraName}`);
  });
  es.onerror = () => { $('#statusDot').className = 'dot warn'; };
  es.onopen = () => loadStatus();
}

// ---------- wiring ----------
document.addEventListener('click', (e) => {
  const t = e.target;
  const card = t.closest('.clip');
  if (card) return openClip(card.dataset.id);
  const live = t.closest('[data-live]');
  if (live) return startLive(live.dataset.live);
  const rec = t.closest('[data-rec]');
  if (rec) {
    api(`/api/cameras/${encodeURIComponent(rec.dataset.rec)}/record`, { method: 'POST' }).then(() => toast('Recording…')).catch((er) => toast(er.message));
    return;
  }
  const close = t.closest('[data-close]');
  if (close) return closeSheet(close.closest('.sheet').id);
  const tab = t.closest('#tabs button');
  if (tab) {
    for (const b of document.querySelectorAll('#tabs button')) b.classList.toggle('on', b === tab);
    filter = tab.dataset.f;
    loadClips();
    return;
  }
  if (t.closest('#moreBtn')) loadClips(true);
});

$('#refreshBtn').onclick = () => { loadStatus(); loadClips(); };
$('#settingsBtn').onclick = openSettings;
$('#sSave').onclick = saveSettings;
$('#sApp').onclick = () => window.DoorCamApp?.openSettings();
$('#sQr').onclick = showBigQr;
$('#sDirSave').onclick = changeFolder;
$('#appUpdateBtn').onclick = () => {
  window.DoorCamApp.download(new URL('/doorcam.apk', location.href).href);
  toast('Downloading… tap the download notification to install the update', 6000);
};
$('#pDownload').onclick = (e) => {
  if (!inApp) return;
  e.preventDefault();
  window.DoorCamApp.download(new URL($('#pDownload').getAttribute('href'), location.href).href);
};
$('#pPrev').onclick = () => step(-1);
$('#pNext').onclick = () => step(1);
$('#pStar').onclick = async () => {
  if (!current) return;
  const c = await api(`/api/clips/${current.id}/star`, { method: 'POST', body: JSON.stringify({ starred: !current.starred }) });
  current.starred = c.starred;
  const i = clips.findIndex((x) => x.id === c.id);
  if (i >= 0) clips[i] = c;
  $('#pStar').textContent = c.starred ? '★ Kept' : '☆ Keep';
  render();
};
$('#pDelete').onclick = async () => {
  if (!current || !confirm('Delete this clip? This cannot be undone.')) return;
  const id = current.id;
  const i = clips.findIndex((x) => x.id === id);
  await api('/api/clips/' + id, { method: 'DELETE' });
  clips = clips.filter((x) => x.id !== id);
  render();
  const next = clips[i] || clips[i - 1];
  if (next && next.status !== 'recording') openClip(next.id); else closeSheet('player');
};
$('#lStop').onclick = () => closeSheet('live');
$('#lUnmute').onclick = () => { const v = $('#lVideo'); v.muted = !v.muted; $('#lUnmute').textContent = v.muted ? 'Unmute' : 'Mute'; };

window.addEventListener('keydown', (e) => {
  if (e.key === 'Escape') for (const s of document.querySelectorAll('.sheet.open')) closeSheet(s.id);
  if ($('#player').classList.contains('open')) { if (e.key === 'ArrowLeft') step(-1); if (e.key === 'ArrowRight') step(1); }
});

// Android back button support (called from the app)
window.doorcamBack = () => {
  const open = [...document.querySelectorAll('.sheet.open')];
  if (!open.length) return false;
  closeSheet(open[open.length - 1].id);
  return true;
};

function handleHash() {
  if (location.hash === '#settings') { history.replaceState(null, '', location.pathname); openSettings(); return; }
  const m = /clip=([\w-]+)/.exec(location.hash);
  if (m) openClip(m[1]);
}
window.addEventListener('hashchange', handleHash);
window.addEventListener('pagehide', () => stopLive());

(async () => {
  await Promise.all([loadStatus(), loadClips()]);
  connectEvents();
  handleHash();
  setInterval(loadStatus, 60000);
})();
