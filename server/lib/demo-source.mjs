// Fake doorbell for testing everything without a Ring account: `npm run demo`.
// Generates a ring/motion event every DEMO_INTERVAL seconds using ffmpeg test video.
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { ffmpegBin, run } from './store.mjs';

export function createDemoSource({ intervalSec = 90 } = {}) {
  const listeners = [];
  const cam = { id: 'demo1', name: 'Front Door (demo)', model: 'demo', battery: 87, hasBattery: true, offline: false, isDoorbell: true };
  let n = 0;
  const src = (secs) => [
    '-f', 'lavfi', '-i', `testsrc2=size=1280x720:rate=15${secs ? `:duration=${secs}` : ''}`,
    '-f', 'lavfi', '-i', `sine=frequency=330${secs ? `:duration=${secs}` : ''}`,
  ];
  return {
    name: 'demo',
    start() {
      setInterval(() => {
        const kind = n++ % 3 === 0 ? 'ding' : 'motion';
        for (const fn of listeners) fn(cam.id, kind, { subtype: kind === 'ding' ? 'ding' : 'human' });
      }, intervalSec * 1000);
    },
    status: () => ({ state: 'connected', lastError: null, demo: true }),
    cameras: () => [cam],
    onEvent: (fn) => listeners.push(fn),
    async record(id, seconds, outPath) {
      const tmp = outPath + '.part';
      await run(ffmpegBin(), ['-y', '-re', ...src(seconds), '-c:v', 'libx264', '-preset', 'veryfast', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-shortest', '-movflags', '+faststart', '-f', 'mp4', tmp], (seconds + 30) * 1000);
      if (fs.existsSync(tmp)) fs.renameSync(tmp, outPath);
    },
    async webrtc() {
      throw new Error('WebRTC not available in demo mode');
    },
    async hls(id, dir) {
      const p = spawn(ffmpegBin(), ['-y', '-re', ...src(0), '-c:v', 'libx264', '-preset', 'veryfast', '-g', '30', '-pix_fmt', 'yuv420p', '-c:a', 'aac',
        '-f', 'hls', '-hls_time', '2', '-hls_list_size', '6', '-hls_flags', 'delete_segments', path.join(dir, 'index.m3u8')], { windowsHide: true, stdio: 'ignore' });
      return { stop: () => p.kill(), onEnded: (fn) => p.on('close', fn) };
    },
  };
}
