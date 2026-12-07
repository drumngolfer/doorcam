// Talks to Ring's cloud using the free features (push notifications + live view).
import fs from 'node:fs';
import path from 'node:path';
import { RingApi, PushNotificationAction } from 'ring-client-api';
import { TOKEN_FILE } from './config.mjs';
import { log } from './log.mjs';
import { ffmpegBin } from './store.mjs';

export function createRingSource() {
  let api = null;
  let cams = [];
  let state = 'starting';
  let lastError = null;
  const listeners = [];

  function readToken() {
    try { return JSON.parse(fs.readFileSync(TOKEN_FILE, 'utf8')).refreshToken || null; } catch { return null; }
  }
  function saveToken(t) {
    fs.writeFileSync(TOKEN_FILE, JSON.stringify({ refreshToken: t, updatedAt: new Date().toISOString() }));
  }

  async function connect() {
    const refreshToken = readToken();
    if (!refreshToken) {
      state = 'needs-login';
      lastError = 'Not logged in to Ring yet. Use "Log in to Ring" in the DoorCam tray menu (or run "npm run login").';
      log(lastError);
      setTimeout(connect, 30000); // pick up the token once login.mjs writes it
      return;
    }
    try {
      api?.disconnect();
      api = new RingApi({
        refreshToken,
        controlCenterDisplayName: 'DoorCam Recorder',
        avoidSnapshotBatteryDrain: true,
        cameraStatusPollingSeconds: 60,
        ffmpegPath: ffmpegBin(),
      });
      api.onRefreshTokenUpdated.subscribe(({ newRefreshToken }) => saveToken(newRefreshToken));
      cams = await api.getCameras();
      for (const cam of cams) {
        cam.onNewNotification.subscribe((n) => {
          const cat = n?.android_config?.category;
          const kind = cat === PushNotificationAction.Ding ? 'ding' : cat === PushNotificationAction.Motion ? 'motion' : null;
          if (!kind) return;
          const subtype = n?.data?.event?.ding?.detection_type || n?.data?.event?.ding?.subtype || '';
          for (const fn of listeners) fn(String(cam.id), kind, { subtype });
        });
      }
      state = 'connected';
      lastError = null;
      log(`Ring connected: ${cams.map((c) => `${c.name} (${c.model}, battery ${c.batteryLevel ?? '?'}%)`).join(', ') || 'no cameras found'}`);
    } catch (e) {
      state = 'error';
      lastError = String(e?.message || e);
      log('Ring connect failed:', lastError, '- retrying in 60s');
      setTimeout(connect, 60000);
    }
  }

  const find = (id) => {
    const c = cams.find((x) => String(x.id) === String(id));
    if (!c) throw new Error('Unknown camera');
    return c;
  };

  return {
    name: 'ring',
    start: connect,
    status: () => ({ state, lastError }),
    cameras: () =>
      cams.map((c) => ({
        id: String(c.id),
        name: c.name,
        model: c.model,
        battery: c.batteryLevel,
        hasBattery: c.hasBattery,
        offline: c.isOffline,
        isDoorbell: c.isDoorbot,
      })),
    onEvent: (fn) => listeners.push(fn),

    async record(id, seconds, outPath) {
      const cam = find(id);
      const tmp = outPath + '.part';
      const session = await cam.streamVideo({
        output: ['-t', String(seconds), '-movflags', '+faststart', '-f', 'mp4', tmp],
      });
      await new Promise((resolve) => {
        const t = setTimeout(() => { session.stop(); resolve(); }, (seconds + 45) * 1000);
        session.onCallEnded.subscribe(() => { clearTimeout(t); resolve(); });
      });
      if (fs.existsSync(tmp)) fs.renameSync(tmp, outPath);
    },

    async webrtc(id, offerSdp) {
      const session = find(id).createSimpleWebRtcSession();
      const answer = await session.start(offerSdp);
      return { answer, end: () => session.end().catch(() => {}) };
    },

    async hls(id, dir) {
      const session = await find(id).streamVideo({
        output: ['-f', 'hls', '-hls_time', '2', '-hls_list_size', '6', '-hls_flags', 'delete_segments', path.join(dir, 'index.m3u8')],
      });
      return { stop: () => session.stop(), onEnded: (fn) => session.onCallEnded.subscribe(fn) };
    },
  };
}
