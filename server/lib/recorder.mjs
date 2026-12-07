// Turns doorbell events into clips, with battery-friendly rules.
import { config } from './config.mjs';
import { log } from './log.mjs';
import { emit } from './events.mjs';
import { newClip, finishClip, clipPath, upgradeKind, removeClip } from './store.mjs';

export function createRecorder(source) {
  const active = new Map(); // cameraId -> clip being recorded
  const lastEnd = new Map(); // cameraId -> ms

  function camInfo(id) {
    return source.cameras().find((c) => c.id === String(id)) || { id: String(id), name: 'Camera' };
  }

  async function record(cameraId, kind) {
    const cam = camInfo(cameraId);
    const clip = newClip({ cameraId: cam.id, cameraName: cam.name, kind });
    active.set(cam.id, clip);
    emit('clip_started', clip);
    log(`recording ${kind} on ${cam.name} for ${config.clipSeconds}s -> ${clip.file}`);
    try {
      await source.record(cam.id, config.clipSeconds, clipPath(clip));
      const done = await finishClip(clip);
      if (done) {
        emit('clip_ready', done);
        log(`saved ${done.file} (${done.duration ?? '?'}s, ${Math.round((done.size || 0) / 1024)} KB)`);
      } else {
        emit('clip_failed', { id: clip.id });
      }
    } catch (e) {
      log(`recording failed on ${cam.name}:`, e?.message || e);
      removeClip(clip.id);
      emit('clip_failed', { id: clip.id, error: String(e?.message || e) });
    } finally {
      active.delete(cam.id);
      lastEnd.set(cam.id, Date.now());
    }
    return clip;
  }

  function onEvent(cameraId, kind, info = {}) {
    const cam = camInfo(cameraId);
    const current = active.get(cam.id);
    log(`event: ${kind}${info.subtype ? ` (${info.subtype})` : ''} on ${cam.name}`);

    const notify = kind === 'ding' ? config.notifyDing : config.notifyMotion;
    const announce = (clipId) => {
      if (notify) emit('doorbell', { kind, subtype: info.subtype || '', cameraId: cam.id, cameraName: cam.name, clipId, at: new Date().toISOString() });
    };

    if (current) {
      if (kind === 'ding') upgradeKind(current, 'ding');
      announce(current.id);
      return;
    }
    if (kind === 'ding' && !config.recordDing) return announce(null);
    if (kind === 'motion') {
      if (!config.recordMotion) return announce(null);
      const since = Date.now() - (lastEnd.get(cam.id) || 0);
      if (since < config.cooldownSeconds * 1000) {
        log(`motion ignored: cooldown (${Math.round(since / 1000)}s since last clip)`);
        return;
      }
      if (cam.hasBattery && cam.battery != null && cam.battery < config.minBatteryForMotion) {
        log(`motion not recorded: battery ${cam.battery}% < ${config.minBatteryForMotion}%`);
        return announce(null);
      }
    }
    const clip = record(cam.id, kind);
    // newClip runs synchronously inside record(), so the id is ready now
    announce(active.get(cam.id)?.id ?? null);
    return clip;
  }

  source.onEvent(onEvent);

  return {
    onEvent,
    recordNow(cameraId) {
      const cam = camInfo(cameraId);
      if (active.get(cam.id)) return active.get(cam.id);
      record(cam.id, 'manual');
      return active.get(cam.id);
    },
    activeRecordings: () => [...active.values()].map((c) => c.id),
  };
}
