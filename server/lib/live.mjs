// On-demand live view. WebRTC goes phone <-> Ring directly (lowest delay);
// HLS through this computer is the fallback. Both auto-stop to save battery.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { config, LIVE_DIR } from './config.mjs';
import { log } from './log.mjs';

export function createLive(source) {
  const rtc = new Map(); // sessionId -> { end, timer }
  const hls = new Map(); // cameraId -> { stop, lastHit, started, dir }

  async function startWebrtc(cameraId, offerSdp) {
    const { answer, end } = await source.webrtc(cameraId, offerSdp);
    const id = crypto.randomUUID();
    const timer = setTimeout(() => endWebrtc(id), config.liveMaxSeconds * 1000);
    rtc.set(id, { end, timer });
    log(`live (webrtc) started on camera ${cameraId}`);
    return { id, sdp: answer, maxSeconds: config.liveMaxSeconds };
  }

  function endWebrtc(id) {
    const s = rtc.get(id);
    if (!s) return false;
    clearTimeout(s.timer);
    rtc.delete(id);
    s.end();
    log('live (webrtc) ended');
    return true;
  }

  async function startHls(cameraId) {
    const key = String(cameraId).replace(/[^\w-]/g, '');
    let s = hls.get(key);
    if (!s) {
      const dir = path.join(LIVE_DIR, key);
      fs.rmSync(dir, { recursive: true, force: true });
      fs.mkdirSync(dir, { recursive: true });
      const handle = await source.hls(cameraId, dir);
      s = { ...handle, dir, lastHit: Date.now(), started: Date.now() };
      hls.set(key, s);
      handle.onEnded?.(() => { if (hls.get(key) === s) hls.delete(key); });
      log(`live (hls) started on camera ${cameraId}`);
    }
    const playlist = path.join(s.dir, 'index.m3u8');
    for (let i = 0; i < 60 && !fs.existsSync(playlist); i++) await new Promise((r) => setTimeout(r, 500));
    if (!fs.existsSync(playlist)) {
      stopHls(key);
      throw new Error('Live stream did not start (doorbell may be asleep or offline)');
    }
    return { url: `/media/live/${key}/index.m3u8`, maxSeconds: config.liveMaxSeconds };
  }

  function stopHls(key) {
    const s = hls.get(key);
    if (!s) return false;
    hls.delete(key);
    try { s.stop(); } catch {}
    log('live (hls) stopped');
    return true;
  }

  function touchHls(key) {
    const s = hls.get(key);
    if (s) s.lastHit = Date.now();
  }

  setInterval(() => {
    for (const [key, s] of hls) {
      if (Date.now() - s.lastHit > 20000 || Date.now() - s.started > config.liveMaxSeconds * 1000) stopHls(key);
    }
  }, 5000);

  return { startWebrtc, endWebrtc, startHls, stopHls, touchHls, activeCount: () => rtc.size + hls.size };
}
