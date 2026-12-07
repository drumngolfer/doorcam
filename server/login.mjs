// One-time Ring login. You type your Ring email, password and 2FA code here;
// only the resulting refresh token is saved (data/ring-token.json), never the password.
import fs from 'node:fs';
import readline from 'node:readline';
import { RingRestClient } from 'ring-client-api/rest-client';
import { TOKEN_FILE } from './lib/config.mjs';

// One readline for the whole session. (Opening/closing one per question and then calling
// process.exit() right away crashes Node on Windows: "UV_HANDLE_CLOSING ... async.c".)
const rl = readline.createInterface({ input: process.stdin, output: process.stdout, terminal: process.stdin.isTTY });
let muted = false;
const realWrite = rl._writeToOutput.bind(rl);
rl._writeToOutput = (s) => {
  if (!muted) return realWrite(s);
  if (s === '\r\n' || s === '\n' || s === '\r') return realWrite(s);
  realWrite('*'.repeat([...s].length));
};

// Queue lines so nothing is lost if text is pasted faster than the prompts appear.
const lines = [];
const waiters = [];
let closed = false;
rl.on('line', (l) => {
  muted = false;
  if (waiters.length) waiters.shift()(l.trim());
  else lines.push(l.trim());
});
rl.on('close', () => {
  closed = true;
  while (waiters.length) waiters.shift()(null);
});

function ask(q, hidden = false) {
  realWrite(q);
  muted = hidden && process.stdin.isTTY;
  if (lines.length) { muted = false; return Promise.resolve(lines.shift()); }
  if (closed) return Promise.resolve(null);
  return new Promise((resolve) => waiters.push(resolve));
}

function finish(code) {
  rl.close();
  // let stdin/readline handles finish closing before exiting (avoids the libuv assert)
  setTimeout(() => process.exit(code), 300);
}

async function main() {
  console.log('\nDoorCam - Ring login (one time). Your password is not stored.\n');
  const email = await ask('Ring email: ');
  const password = await ask('Ring password: ', true);
  if (!email || !password) {
    console.error('\nEmail and password are both needed.');
    return finish(1);
  }
  const client = new RingRestClient({ email, password, controlCenterDisplayName: 'DoorCam Recorder' });

  async function with2fa() {
    const code = await ask('2FA code (from text/email/app): ');
    if (code === null) throw new Error('No 2FA code entered');
    try {
      return await client.getAuth(code);
    } catch {
      console.log('That code did not work, try again.');
      return with2fa();
    }
  }

  let auth;
  try {
    auth = await client.getCurrentAuth();
  } catch (e) {
    if (client.promptFor2fa) {
      console.log(client.promptFor2fa);
      auth = await with2fa();
    } else {
      console.error('\nLogin failed:', e?.message || e);
      console.error('Check your email/password and try again.');
      return finish(1);
    }
  }
  fs.writeFileSync(TOKEN_FILE, JSON.stringify({ refreshToken: auth.refresh_token, updatedAt: new Date().toISOString() }));
  console.log(`\nLogged in. Token saved to ${TOKEN_FILE}`);
  console.log('The recorder will pick it up within 30 seconds (or restart it).');
  finish(0);
}

main().catch((e) => {
  console.error('\nLogin error:', e?.message || e);
  finish(1);
});
