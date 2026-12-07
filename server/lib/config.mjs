// Config + paths. config.json is created on first run with sensible defaults
// for a BATTERY doorbell (short clips, cooldown, skip motion on low battery).
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';

export const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
// Where settings + recordings live. The Windows tray app sets DOORCAM_HOME to
// %LOCALAPPDATA%\DoorCam so updates/uninstalls of the program never touch your data.
export const HOME = process.env.DOORCAM_HOME ? path.resolve(process.env.DOORCAM_HOME) : ROOT;
export const DATA = path.join(HOME, 'data');
export const THUMBS_DIR = path.join(DATA, 'thumbs');
export const LIVE_DIR = path.join(DATA, 'live');
export const TOKEN_FILE = path.join(DATA, 'ring-token.json');
export const INDEX_FILE = path.join(DATA, 'clips.json');
export const CONFIG_FILE = path.join(HOME, 'config.json');
export const LOCAL_LOGIN_FILE = path.join(DATA, 'local-login.token');
export const PUBLIC_DIR = path.join(ROOT, 'public');
export const APK_FILE = path.join(ROOT, 'doorcam.apk');

for (const d of [DATA, THUMBS_DIR, LIVE_DIR]) fs.mkdirSync(d, { recursive: true });

const DEFAULTS = {
  port: 8787,
  apiKey: '', // generated on first run
  clipSeconds: 20, // battery doorbell: keep clips short
  cooldownSeconds: 45, // ignore new motion for this long after a clip
  recordMotion: true,
  recordDing: true,
  notifyMotion: true,
  notifyDing: true,
  minBatteryForMotion: 15, // skip motion recordings below this battery %, rings still record
  retentionDays: 14, // starred clips are never deleted
  liveMaxSeconds: 120, // live view auto-stops after this long (battery)
  ffmpegPath: '', // blank = find ffmpeg on PATH
  clipsDir: '', // where videos are saved; blank = data\clips
};

// Keys the web UI / app may change.
export const EDITABLE = [
  'clipSeconds', 'cooldownSeconds', 'recordMotion', 'recordDing', 'notifyMotion',
  'notifyDing', 'minBatteryForMotion', 'retentionDays', 'liveMaxSeconds',
];

function load() {
  let cfg = {};
  if (fs.existsSync(CONFIG_FILE)) {
    // fail loudly rather than silently replacing the access key with a new one
    cfg = JSON.parse(fs.readFileSync(CONFIG_FILE, 'utf8').replace(/^﻿/, ''));
  }
  cfg = { ...DEFAULTS, ...cfg };
  if (!cfg.apiKey) cfg.apiKey = crypto.randomBytes(18).toString('base64url');
  fs.writeFileSync(CONFIG_FILE, JSON.stringify(cfg, null, 2));
  return cfg;
}

export const config = load();

// Videos go to config.clipsDir if set (e.g. "E:\\DoorCam Clips"), otherwise data\clips.
// Changeable at runtime from Settings / the tray (see store.changeClipsDir).
export const DEFAULT_CLIPS_DIR = path.join(DATA, 'clips');
let clipsDirPath = config.clipsDir ? path.resolve(config.clipsDir) : DEFAULT_CLIPS_DIR;
try { fs.mkdirSync(clipsDirPath, { recursive: true }); } catch (e) {
  // e.g. a USB drive that isn't plugged in: fall back rather than refuse to start
  console.error(`Recordings folder ${clipsDirPath} unavailable (${e.code}); using ${DEFAULT_CLIPS_DIR}`);
  clipsDirPath = DEFAULT_CLIPS_DIR;
  fs.mkdirSync(clipsDirPath, { recursive: true });
}
export function getClipsDir() {
  return clipsDirPath;
}
export function setClipsDir(dir) {
  clipsDirPath = dir;
  config.clipsDir = path.resolve(dir) === path.resolve(DEFAULT_CLIPS_DIR) ? '' : dir;
  fs.writeFileSync(CONFIG_FILE, JSON.stringify(config, null, 2));
}

export function updateConfig(patch) {
  for (const k of EDITABLE) {
    if (!(k in patch)) continue;
    const def = DEFAULTS[k];
    let v = patch[k];
    if (typeof def === 'boolean') v = Boolean(v);
    else if (typeof def === 'number') {
      v = Number(v);
      if (!Number.isFinite(v) || v < 0) continue;
    }
    config[k] = v;
  }
  config.clipSeconds = Math.min(Math.max(config.clipSeconds, 5), 180);
  config.liveMaxSeconds = Math.min(Math.max(config.liveMaxSeconds, 15), 600);
  fs.writeFileSync(CONFIG_FILE, JSON.stringify(config, null, 2));
  return publicConfig();
}

export function publicConfig() {
  return Object.fromEntries(EDITABLE.map((k) => [k, config[k]]));
}
