// Clip index (data/clips.json) + thumbnails + retention cleanup.
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { createRequire } from 'node:module';
import { config, getClipsDir, setClipsDir, DEFAULT_CLIPS_DIR, THUMBS_DIR, INDEX_FILE } from './config.mjs';
import { log } from './log.mjs';

let clips = [];
try { clips = JSON.parse(fs.readFileSync(INDEX_FILE, 'utf8')); } catch {}
// Anything left "recording" from a crash: keep it if the file exists, else drop it.
clips = clips.filter((c) => {
  if (c.status !== 'recording') return true;
  const ok = fs.existsSync(clipPath(c));
  if (ok) c.status = 'ready';
  return ok;
});

// Half-written recordings from a crash/shutdown
try {
  for (const d of fs.readdirSync(getClipsDir())) {
    const dir = path.join(getClipsDir(), d);
    if (!fs.statSync(dir).isDirectory()) continue;
    for (const f of fs.readdirSync(dir)) if (f.endsWith('.part')) fs.rmSync(path.join(dir, f), { force: true });
  }
} catch {}

let saveTimer = null;
function writeIndex() {
  const tmp = INDEX_FILE + '.tmp';
  fs.writeFileSync(tmp, JSON.stringify(clips, null, 1));
  fs.renameSync(tmp, INDEX_FILE);
}
function save() {
  clearTimeout(saveTimer);
  saveTimer = setTimeout(writeIndex, 200);
}
/** Write the clip list right now (used on shutdown). */
export function flush() {
  clearTimeout(saveTimer);
  try { writeIndex(); } catch {}
}

// ffmpeg: config.ffmpegPath, else the copy npm may have downloaded with
// ring-client-api (ffmpeg-for-homebridge), else whatever "ffmpeg" is on PATH.
let bundledFfmpeg;
try { bundledFfmpeg = createRequire(import.meta.url)('ffmpeg-for-homebridge'); } catch {}
export function ffmpegBin() {
  return config.ffmpegPath || bundledFfmpeg || 'ffmpeg';
}
function ffprobeBin() {
  const f = ffmpegBin();
  if (f === 'ffmpeg') return 'ffprobe';
  return f.replace(/ffmpeg(\.exe)?$/i, (m, ext) => 'ffprobe' + (ext || ''));
}

export function run(bin, args, timeoutMs = 60000) {
  return new Promise((resolve) => {
    let out = '';
    let err = '';
    const p = spawn(bin, args, { windowsHide: true });
    const t = setTimeout(() => p.kill('SIGKILL'), timeoutMs);
    p.stdout.on('data', (d) => (out += d));
    p.stderr.on('data', (d) => (err += d));
    p.on('error', (e) => { clearTimeout(t); resolve({ code: -1, out, err: String(e) }); });
    p.on('close', (code) => { clearTimeout(t); resolve({ code, out, err }); });
  });
}

export function newClip({ cameraId, cameraName, kind }) {
  const d = new Date();
  const pad = (n) => String(n).padStart(2, '0');
  const day = `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
  const stamp = `${pad(d.getHours())}${pad(d.getMinutes())}${pad(d.getSeconds())}`;
  const id = `${day.replaceAll('-', '')}-${stamp}-${cameraId}`;
  fs.mkdirSync(path.join(getClipsDir(), day), { recursive: true });
  const clip = {
    id,
    cameraId: String(cameraId),
    cameraName,
    kind, // 'ding' | 'motion' | 'manual'
    startedAt: d.toISOString(),
    file: `${day}/${id}.mp4`,
    thumb: null,
    duration: null,
    size: null,
    starred: false,
    status: 'recording',
  };
  clips.unshift(clip);
  save();
  return clip;
}

// clip.dir is set on clips recorded before the folder was changed (and not moved).
export function clipPath(clip) {
  return path.join(clip.dir || getClipsDir(), clip.file);
}

export async function finishClip(clip) {
  const file = clipPath(clip);
  if (!fs.existsSync(file) || fs.statSync(file).size < 2000) {
    log(`clip ${clip.id} produced no video, removing`);
    removeClip(clip.id);
    return null;
  }
  clip.size = fs.statSync(file).size;
  const probe = await run(ffprobeBin(), ['-v', 'error', '-show_entries', 'format=duration', '-of', 'csv=p=0', file], 15000);
  const dur = parseFloat(probe.out);
  if (Number.isFinite(dur)) clip.duration = Math.round(dur * 10) / 10;
  const thumbName = `${clip.id}.jpg`;
  const seek = clip.duration && clip.duration > 3 ? '1.5' : '0';
  const r = await run(ffmpegBin(), ['-y', '-ss', seek, '-i', file, '-frames:v', '1', '-vf', 'scale=480:-2', '-q:v', '5', path.join(THUMBS_DIR, thumbName)], 20000);
  if (r.code === 0) clip.thumb = thumbName;
  clip.status = 'ready';
  // started before a "move my recordings" folder change: follow the others
  if (clip.dir && moveWanted) {
    try { await moveOne(file, path.join(getClipsDir(), clip.file)); delete clip.dir; }
    catch (e) { log(`could not move ${clip.file}: ${e.code || e.message}`); }
  }
  save();
  return clip;
}

export function getClip(id) {
  return clips.find((c) => c.id === id);
}

export function listClips({ before, limit = 60, filter } = {}) {
  let list = clips;
  if (filter === 'ding') list = list.filter((c) => c.kind === 'ding');
  else if (filter === 'motion') list = list.filter((c) => c.kind === 'motion');
  else if (filter === 'starred') list = list.filter((c) => c.starred);
  if (before) list = list.filter((c) => c.startedAt < before);
  return list.slice(0, Math.min(Number(limit) || 60, 500));
}

export function setStar(id, starred) {
  const c = getClip(id);
  if (!c) return null;
  c.starred = Boolean(starred);
  save();
  return c;
}

export function upgradeKind(clip, kind) {
  if (kind === 'ding' && clip.kind !== 'ding') {
    clip.kind = 'ding';
    save();
  }
}

export function removeClip(id) {
  const i = clips.findIndex((c) => c.id === id);
  if (i < 0) return false;
  const [c] = clips.splice(i, 1);
  for (const f of [clipPath(c), c.thumb && path.join(THUMBS_DIR, c.thumb)]) {
    if (f) fs.rm(f, { force: true }, () => {});
  }
  save();
  return true;
}

export function stats() {
  const bytes = clips.reduce((s, c) => s + (c.size || 0), 0);
  return { count: clips.length, starred: clips.filter((c) => c.starred).length, bytes };
}

// ---------- changing the recordings folder ----------
let moveWanted = false;
let moveState = { moving: false, done: 0, total: 0, failed: 0, error: null };
export function storageInfo() {
  return { clipsDir: getClipsDir(), defaultDir: DEFAULT_CLIPS_DIR, move: moveState };
}

/**
 * Point new recordings at `dir`. Existing clips keep playing from where they are
 * (their old folder is remembered); with `move` they are moved over in the background.
 */
export async function changeClipsDir(dir, move) {
  dir = String(dir || '').trim();
  const target = dir ? path.resolve(dir) : DEFAULT_CLIPS_DIR;
  if (dir && !path.isAbsolute(dir)) throw new Error('Use a full path, e.g. D:\\DoorCam Clips');
  if (moveState.moving) throw new Error('Still moving recordings from the last change, try again shortly');
  fs.mkdirSync(target, { recursive: true });
  const probe = path.join(target, `.doorcam-write-test-${process.pid}`);
  try { fs.writeFileSync(probe, 'ok'); fs.rmSync(probe); }
  catch (e) { throw new Error(`Can't write to that folder (${e.code || e.message})`); }

  const old = getClipsDir();
  if (path.resolve(old).toLowerCase() !== target.toLowerCase()) {
    for (const c of clips) if (!c.dir) c.dir = old; // remember where existing clips live
    setClipsDir(target);
    for (const c of clips) if (c.dir && path.resolve(c.dir).toLowerCase() === target.toLowerCase()) delete c.dir;
    save();
    log(`recordings folder changed: ${old} -> ${target}`);
  }
  moveWanted = !!move;
  if (move) moveClipsHere(); // background
  return storageInfo();
}

async function moveOne(src, dst) {
  await fs.promises.mkdir(path.dirname(dst), { recursive: true });
  try {
    await fs.promises.rename(src, dst);
  } catch (e) {
    if (e.code !== 'EXDEV') throw e; // other drive: copy then delete
    await fs.promises.copyFile(src, dst);
    await fs.promises.rm(src, { force: true });
  }
}

async function moveClipsHere() {
  const todo = clips.filter((c) => c.dir && c.status !== 'recording');
  moveState = { moving: true, done: 0, total: todo.length, failed: 0, error: null };
  const oldDirs = new Set();
  for (const c of todo) {
    const src = path.join(c.dir, c.file);
    const dst = path.join(getClipsDir(), c.file);
    try {
      if (fs.existsSync(src)) await moveOne(src, dst);
      oldDirs.add(path.dirname(src));
      delete c.dir;
      moveState.done++;
    } catch (e) {
      moveState.failed++;
      moveState.error = `${c.file}: ${e.code || e.message}`;
    }
    if (moveState.done % 20 === 0) save();
  }
  save();
  for (const d of oldDirs) { try { if (fs.readdirSync(d).length === 0) fs.rmdirSync(d); } catch {} }
  moveState.moving = false;
  log(`moved ${moveState.done}/${moveState.total} recording(s) to ${getClipsDir()}${moveState.failed ? `, ${moveState.failed} failed (${moveState.error})` : ''}`);
}

export function cleanup() {
  if (!config.retentionDays) return;
  const cutoff = Date.now() - config.retentionDays * 86400000;
  const old = clips.filter((c) => !c.starred && c.status !== 'recording' && Date.parse(c.startedAt) < cutoff);
  for (const c of old) removeClip(c.id);
  if (old.length) log(`retention: deleted ${old.length} clip(s) older than ${config.retentionDays} days`);
  // remove empty day folders
  for (const d of fs.readdirSync(getClipsDir())) {
    const p = path.join(getClipsDir(), d);
    try { if (fs.statSync(p).isDirectory() && fs.readdirSync(p).length === 0) fs.rmdirSync(p); } catch {}
  }
}
