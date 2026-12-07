// Server-sent events bus. Keeps a short replay buffer so the phone gets
// anything it missed during a brief reconnect (via Last-Event-ID).
let nextId = Date.now();
const buffer = [];
const clients = new Set();

export function emit(type, data) {
  const ev = { id: String(nextId++), type, data, at: Date.now() };
  buffer.push(ev);
  while (buffer.length > 100 || (buffer.length && Date.now() - buffer[0].at > 15 * 60000)) buffer.shift();
  for (const res of clients) write(res, ev);
}

function write(res, ev) {
  res.write(`id: ${ev.id}\nevent: ${ev.type}\ndata: ${JSON.stringify(ev.data)}\n\n`);
}

export function subscribe(req, res) {
  res.writeHead(200, {
    'Content-Type': 'text/event-stream',
    'Cache-Control': 'no-cache, no-transform',
    Connection: 'keep-alive',
    'X-Accel-Buffering': 'no',
  });
  res.write('retry: 5000\n\n');
  const last = req.headers['last-event-id'];
  if (last) for (const ev of buffer) if (BigInt(ev.id) > BigInt(last)) write(res, ev);
  clients.add(res);
  const ping = setInterval(() => res.write(`: ping ${Date.now()}\n\n`), 25000);
  req.on('close', () => { clearInterval(ping); clients.delete(res); });
}

export function clientCount() {
  return clients.size;
}
