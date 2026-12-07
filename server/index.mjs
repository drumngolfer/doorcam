// DoorCam recorder: records Ring doorbell events locally and serves them to the
// web UI / Android app.  Run:  npm start   (or  npm run demo  to test without Ring)
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import crypto from 'node:crypto';
import { config, publicConfig, updateConfig, PUBLIC_DIR, getClipsDir, THUMBS_DIR, LIVE_DIR, APK_FILE, ROOT, LOCAL_LOGIN_FILE } from './lib/config.mjs';
import { log } from './lib/log.mjs';
import { subscribe, clientCount } from './lib/events.mjs';
import { listClips, getClip, setStar, removeClip, stats, cleanup, ffmpegBin, run, flush, clipPath, storageInfo, changeClipsDir } from './lib/store.mjs';

// One-click browser login for apps on THIS computer (the tray icon): a random token
// in the data folder, accepted only from 127.0.0.1 / ::1.
const LOCAL_TOKEN = crypto.randomBytes(24).toString('base64url');
fs.writeFileSync(LOCAL_LOGIN_FILE, LOCAL_TOKEN);
const isLoopback = (ip) => ip === '127.0.0.1' || ip === '::1' || ip === '::ffff:127.0.0.1';
const safeNext = (n) => (n && n.startsWith('/') && !n.startsWith('//') && !n.startsWith('/\\') ? n : '/');
import { createRecorder } from './lib/recorder.mjs';
import { createLive } from './lib/live.mjs';
import { createRingSource } from './lib/ring-source.mjs';
import { createDemoSource } from './lib/demo-source.mjs';

const DEMO = process.argv.includes('--demo');
const source = DEMO ? createDemoSource({ intervalSec: Number(process.env.DEMO_INTERVAL) || 90 }) : createRingSource();
const recorder = createRecorder(source);
const live = createLive(source);

// ---------- helpers ----------
const MIME = {
  '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8',
  '.json': 'application/json', '.svg': 'image/svg+xml', '.png': 'image/png', '.jpg': 'image/jpeg',
  '.mp4': 'video/mp4', '.m3u8': 'application/vnd.apple.mpegurl', '.ts': 'video/mp2t', '.m4s': 'video/iso.segment',
  '.webmanifest': 'application/manifest+json', '.apk': 'application/vnd.android.package-archive',
};

function send(res, code, body, headers = {}) {
  const isObj = typeof body === 'object' && !Buffer.isBuffer(body);
  res.writeHead(code, { 'Content-Type': isObj ? 'application/json' : 'text/plain; charset=utf-8', 'Cache-Control': 'no-store', ...headers });
  res.end(isObj ? JSON.stringify(body) : body);
}

function readBody(req, limit = 1e6) {
  return new Promise((resolve, reject) => {
    let data = '';
    req.on('data', (c) => { data += c; if (data.length > limit) { reject(new Error('too large')); req.destroy(); } });
    req.on('end', () => resolve(data));
    req.on('error', reject);
  });
}
async function readJson(req) {
  const t = await readBody(req);
  try { return t ? JSON.parse(t) : {}; } catch { return {}; }
}

function safeJoin(base, rel) {
  const p = path.resolve(base, '.' + path.sep + decodeURIComponent(rel));
  return p.startsWith(path.resolve(base) + path.sep) ? p : null;
}

function serveFile(req, res, file, { cache = 'no-cache' } = {}) {
  let st;
  try { st = fs.statSync(file); } catch { return send(res, 404, 'Not found'); }
  if (!st.isFile()) return send(res, 404, 'Not found');
  const type = MIME[path.extname(file).toLowerCase()] || 'application/octet-stream';
  const range = req.headers.range && /bytes=(\d*)-(\d*)/.exec(req.headers.range);
  const base = { 'Content-Type': type, 'Accept-Ranges': 'bytes', 'Cache-Control': cache };
  if (range) {
    let start = range[1] ? parseInt(range[1], 10) : st.size - parseInt(range[2], 10);
    let end = range[1] && range[2] ? parseInt(range[2], 10) : st.size - 1;
    if (!range[1]) end = st.size - 1;
    if (start >= st.size || start < 0 || end < start) {
      res.writeHead(416, { 'Content-Range': `bytes */${st.size}` });
      return res.end();
    }
    end = Math.min(end, st.size - 1);
    res.writeHead(206, { ...base, 'Content-Range': `bytes ${start}-${end}/${st.size}`, 'Content-Length': end - start + 1 });
    return fs.createReadStream(file, { start, end }).pipe(res);
  }
  res.writeHead(200, { ...base, 'Content-Length': st.size });
  if (req.method === 'HEAD') return res.end();
  fs.createReadStream(file).pipe(res);
}

// ---------- auth ----------
const KEY = Buffer.from(config.apiKey);
function keyOk(k) {
  if (!k) return false;
  const b = Buffer.from(String(k));
  return b.length === KEY.length && crypto.timingSafeEqual(b, KEY);
}
function cookieKey(req) {
  const m = /(?:^|;\s*)dc_key=([^;]+)/.exec(req.headers.cookie || '');
  return m ? decodeURIComponent(m[1]) : null;
}
function authed(req) {
  return keyOk(req.headers['x-api-key']) || keyOk(cookieKey(req));
}

// crude brute-force guard for the login form
const fails = new Map();
function tooManyFails(ip) {
  const f = fails.get(ip);
  return f && f.n >= 10 && Date.now() - f.t < 10 * 60000;
}
function noteFail(ip) {
  const f = fails.get(ip) || { n: 0, t: 0 };
  if (Date.now() - f.t > 10 * 60000) f.n = 0;
  f.n++; f.t = Date.now();
  fails.set(ip, f);
}

// ---------- routes ----------
async function handle(req, res) {
  const url = new URL(req.url, 'http://x');
  const p = url.pathname;
  const ip = req.socket.remoteAddress;

  // public
  if (p === '/api/ping') return send(res, 200, { ok: true, app: 'doorcam', demo: DEMO });
  if (p === '/auth' && req.method === 'POST') {
    if (tooManyFails(ip)) return send(res, 429, 'Too many attempts, wait 10 minutes');
    const form = new URLSearchParams(await readBody(req));
    const next = safeNext(form.get('next'));
    if (!keyOk(form.get('key'))) {
      noteFail(ip);
      res.writeHead(303, { Location: '/login.html?bad=1' });
      return res.end();
    }
    fails.delete(ip);
    res.writeHead(303, {
      'Set-Cookie': `dc_key=${encodeURIComponent(config.apiKey)}; Path=/; Max-Age=31536000; HttpOnly; SameSite=Lax`,
      Location: next,
    });
    return res.end();
  }
  if (p === '/local-login') {
    const t = Buffer.from(url.searchParams.get('t') || '');
    const ok = isLoopback(ip) && t.length === LOCAL_TOKEN.length && crypto.timingSafeEqual(t, Buffer.from(LOCAL_TOKEN));
    if (!ok) { res.writeHead(303, { Location: '/login.html' }); return res.end(); }
    res.writeHead(303, {
      'Set-Cookie': `dc_key=${encodeURIComponent(config.apiKey)}; Path=/; Max-Age=31536000; HttpOnly; SameSite=Lax`,
      Location: safeNext(url.searchParams.get('next')),
    });
    return res.end();
  }
  if (p === '/logout') {
    res.writeHead(303, { 'Set-Cookie': 'dc_key=; Path=/; Max-Age=0', Location: '/login.html' });
    return res.end();
  }
  if (['/login.html', '/style.css', '/icon.svg', '/manifest.webmanifest'].includes(p)) {
    return serveFile(req, res, path.join(PUBLIC_DIR, p.slice(1)));
  }

  if (!authed(req)) {
    if (p.startsWith('/api/') || p.startsWith('/media/')) return send(res, 401, { error: 'unauthorized' });
    res.writeHead(303, { Location: '/login.html' });
    return res.end();
  }

  // ---- authenticated ----
  if (p === '/api/events') return subscribe(req, res);

  // Clean stop requested by the tray app (only from this computer).
  if (p === '/api/shutdown' && req.method === 'POST' && isLoopback(ip)) {
    send(res, 200, { ok: true });
    setTimeout(shutdown, 100);
    return;
  }

  if (p === '/api/status') {
    return send(res, 200, {
      source: source.name,
      ring: source.status(),
      cameras: source.cameras(),
      recording: recorder.activeRecordings(),
      liveSessions: live.activeCount(),
      listeners: clientCount(),
      clips: stats(),
      disk: diskFree,
      clipsDir: getClipsDir(),
      storage: storageInfo(),
      host: os.hostname(),
      config: publicConfig(),
      apk: apkInfo(),
    });
  }

  if (p === '/api/pair') {
    const { lan, tailscale } = await addresses();
    const home = lan ? `${lan}:${config.port}` : '';
    const remote = tailscale ? `${tailscale}:${config.port}` : '';
    const q = new URLSearchParams({ key: config.apiKey, ...(home ? { home } : {}), ...(remote ? { remote } : {}) });
    return send(res, 200, { home, remote, link: `doorcam://pair?${q}` });
  }

  if (p === '/vendor/qrcode.js') {
    return serveFile(req, res, path.join(ROOT, 'node_modules/qrcode-generator/qrcode.js'), { cache: 'max-age=604800' });
  }

  if (p === '/api/config') {
    if (req.method === 'PUT' || req.method === 'POST') return send(res, 200, updateConfig(await readJson(req)));
    return send(res, 200, publicConfig());
  }

  if (p === '/api/clips') {
    return send(res, 200, listClips({ before: url.searchParams.get('before'), limit: url.searchParams.get('limit'), filter: url.searchParams.get('filter') }));
  }

  let m;
  if ((m = /^\/api\/clips\/([\w-]+)$/.exec(p))) {
    const id = m[1];
    if (req.method === 'DELETE') return send(res, removeClip(id) ? 200 : 404, { ok: true });
    const c = getClip(id);
    return c ? send(res, 200, c) : send(res, 404, { error: 'not found' });
  }
  if ((m = /^\/api\/clips\/([\w-]+)\/star$/.exec(p)) && req.method === 'POST') {
    const body = await readJson(req);
    const c = setStar(m[1], body.starred !== false);
    return c ? send(res, 200, c) : send(res, 404, { error: 'not found' });
  }

  if ((m = /^\/api\/cameras\/([\w-]+)\/record$/.exec(p)) && req.method === 'POST') {
    try {
      const clip = recorder.recordNow(m[1]);
      return send(res, 200, clip || { ok: true });
    } catch (e) { return send(res, 400, { error: String(e.message || e) }); }
  }

  if ((m = /^\/api\/live\/([\w-]+)\/webrtc$/.exec(p)) && req.method === 'POST') {
    const body = await readJson(req);
    try { return send(res, 200, await live.startWebrtc(m[1], body.sdp)); }
    catch (e) { return send(res, 502, { error: String(e.message || e) }); }
  }
  if ((m = /^\/api\/live\/session\/([\w-]+)\/end$/.exec(p)) && req.method === 'POST') {
    return send(res, 200, { ok: live.endWebrtc(m[1]) });
  }
  if ((m = /^\/api\/live\/([\w-]+)\/hls$/.exec(p)) && req.method === 'POST') {
    try { return send(res, 200, await live.startHls(m[1])); }
    catch (e) { return send(res, 502, { error: String(e.message || e) }); }
  }
  if ((m = /^\/api\/live\/([\w-]+)\/hls\/stop$/.exec(p)) && req.method === 'POST') {
    return send(res, 200, { ok: live.stopHls(m[1]) });
  }

  // a clip by id, wherever it is stored (folder may have changed)
  if ((m = /^\/media\/clip\/([\w-]+?)(\.mp4)?$/.exec(p))) {
    const c = getClip(m[1]);
    return c ? serveFile(req, res, clipPath(c), { cache: 'private, max-age=86400' }) : send(res, 404, 'Not found');
  }

  if (p === '/api/storage') {
    if (req.method === 'POST' || req.method === 'PUT') {
      const body = await readJson(req);
      try { return send(res, 200, await changeClipsDir(body.clipsDir, !!body.move)); }
      catch (e) { return send(res, 400, { error: String(e.message || e) }); }
    }
    return send(res, 200, storageInfo());
  }

  if (p.startsWith('/media/clips/')) {
    const f = safeJoin(getClipsDir(), p.slice('/media/clips/'.length));
    return f ? serveFile(req, res, f, { cache: 'private, max-age=86400' }) : send(res, 404, 'Not found');
  }
  if (p.startsWith('/media/thumbs/')) {
    const f = safeJoin(THUMBS_DIR, p.slice('/media/thumbs/'.length));
    return f ? serveFile(req, res, f, { cache: 'private, max-age=86400' }) : send(res, 404, 'Not found');
  }
  if ((m = /^\/media\/live\/([\w-]+)\/(.+)$/.exec(p))) {
    live.touchHls(m[1]);
    const f = safeJoin(path.join(LIVE_DIR, m[1]), m[2]);
    return f ? serveFile(req, res, f, { cache: 'no-store' }) : send(res, 404, 'Not found');
  }
  if (p === '/vendor/hls.js') {
    return serveFile(req, res, path.join(ROOT, 'node_modules/hls.js/dist/hls.min.js'), { cache: 'max-age=604800' });
  }
  if (p === '/doorcam.apk') {
    return serveFile(req, res, APK_FILE, { cache: 'no-cache' });
  }

  // static UI
  const f = p === '/' ? path.join(PUBLIC_DIR, 'index.html') : safeJoin(PUBLIC_DIR, p.slice(1));
  return f ? serveFile(req, res, f) : send(res, 404, 'Not found');
}

// ---------- addresses for phone pairing ----------
let tsCache = null;
async function addresses() {
  const nets = Object.entries(os.networkInterfaces()).flatMap(([name, list]) => (list || []).map((i) => ({ name, ...i })))
    .filter((i) => i.family === 'IPv4' && !i.internal);
  const isPrivate = (a) => /^(192\.168\.|10\.|172\.(1[6-9]|2\d|3[01])\.)/.test(a);
  const lan = nets.find((i) => isPrivate(i.address) && !/tailscale|vethernet|virtual|vmware|vbox|wsl/i.test(i.name))?.address
    || nets.find((i) => isPrivate(i.address))?.address || '';
  if (tsCache === null) {
    const bins = process.platform === 'win32' ? ['tailscale', 'C:\\Program Files\\Tailscale\\tailscale.exe'] : ['tailscale'];
    for (const b of bins) {
      const r = await run(b, ['ip', '-4'], 5000);
      if (r.code === 0 && /^100\./.test(r.out.trim())) { tsCache = r.out.trim().split(/\s+/)[0]; break; }
    }
    if (!tsCache) tsCache = nets.find((i) => /tailscale/i.test(i.name))?.address || '';
    setTimeout(() => { tsCache = null; }, 10 * 60000);
  }
  return { lan, tailscale: tsCache };
}

// ---------- Android app shipped with this install (for the in-app update banner) ----------
function apkInfo() {
  if (!fs.existsSync(APK_FILE)) return false;
  try { return { ...JSON.parse(fs.readFileSync(path.join(ROOT, 'apk.json'), 'utf8')), available: true }; }
  catch { return { available: true }; }
}

// ---------- disk free (for the status bar) ----------
let diskFree = null;
async function updateDisk() {
  try {
    const s = await fs.promises.statfs(getClipsDir());
    diskFree = { freeBytes: s.bavail * s.bsize, totalBytes: s.blocks * s.bsize };
  } catch {}
}

// ---------- start ----------
async function main() {
  const probe = await run(ffmpegBin(), ['-version'], 10000);
  if (probe.code !== 0) {
    log(`ffmpeg not found (tried "${ffmpegBin()}"). Install ffmpeg or set "ffmpegPath" in config.json.`);
    process.exit(1);
  }
  const server = http.createServer((req, res) => {
    handle(req, res).catch((e) => {
      log('request error', req.url, e?.stack || e);
      if (!res.headersSent) send(res, 500, { error: 'server error' });
      else res.end();
    });
  });
  server.on('error', (e) => {
    log(e.code === 'EADDRINUSE' ? `Port ${config.port} is already in use (is DoorCam already running?)` : `server error: ${e.message}`);
    process.exit(2);
  });
  server.listen(config.port, '0.0.0.0', () => {
    const ips = Object.values(os.networkInterfaces()).flat().filter((i) => i && i.family === 'IPv4' && !i.internal).map((i) => i.address);
    log(`DoorCam ${DEMO ? 'DEMO ' : ''}server on port ${config.port}: ${ips.map((ip) => `http://${ip}:${config.port}`).join('  ')}`);
  });
  await updateDisk();
  setInterval(updateDisk, 5 * 60000);
  cleanup();
  setInterval(cleanup, 60 * 60000);
  await source.start();
}

function shutdown() {
  log('shutting down');
  flush();
  try { fs.rmSync(LOCAL_LOGIN_FILE, { force: true }); } catch {}
  process.exit(0);
}
process.on('SIGINT', shutdown);
process.on('SIGTERM', shutdown);
process.on('unhandledRejection', (e) => log('unhandled:', e?.stack || e));
process.on('uncaughtException', (e) => log('uncaught:', e?.stack || e));
main();
