const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs/promises');
const http = require('node:http');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const { setTimeout: delay } = require('node:timers/promises');

const appRoot = path.resolve(__dirname, '..');
const { version } = require('../package.json');

test('a conflicting HTTP service leaves James PDF listening on an available port', { timeout: 35000 }, async (t) => {
  const occupied = http.createServer((req, res) => res.end('other service'));
  occupied.listen(0);
  await once(occupied, 'listening');
  const preferredPort = occupied.address().port;
  t.after(() => new Promise((resolve) => occupied.close(resolve)));

  const temp = await fs.mkdtemp(path.join(os.tmpdir(), 'jamepdf-startup-test-'));
  t.after(() => fs.rm(temp, { recursive: true, force: true }));
  await Promise.all([
    fs.copyFile(path.join(appRoot, 'server.js'), path.join(temp, 'server.js')),
    fs.copyFile(path.join(appRoot, 'package.json'), path.join(temp, 'package.json')),
    fs.writeFile(path.join(temp, 'update-service.js'), `
      exports.createUpdateService = () => ({
        prepareInstall() { throw new Error('test updater'); },
      });
    `),
  ]);
  const startupFile = path.join(temp, 'startup.status');
  const server = spawn(process.execPath, ['server.js'], {
    cwd: temp,
    env: {
      ...process.env,
      NODE_PATH: path.join(appRoot, 'node_modules'),
      PORT: String(preferredPort),
      JAMEPDF_STARTUP_FILE: startupFile,
      TEMP: temp,
      TMP: temp,
      TMPDIR: temp,
      USERPROFILE: temp,
      HOME: temp,
      JAVA_HOME: temp,
    },
    stdio: 'ignore',
  });
  try {
    const status = await readStartupStatus(startupFile, server);
    const [port, pid] = status.split(' ').map(Number);
    assert.ok(port > 0 && port !== preferredPort, status);
    assert.equal(pid, server.pid);

    const ready = await fetch(`http://127.0.0.1:${port}/api/launcher/ready`);
    assert.equal(ready.status, 204);
    assert.equal(ready.headers.get('X-JamePDF-Server'), `${version} ${pid}`);

    const otherService = await fetch(`http://127.0.0.1:${preferredPort}/`);
    assert.equal(await otherService.text(), 'other service');

    const fromActivePort = await fetch(`http://127.0.0.1:${port}/api/update/install`, {
      method: 'POST',
      headers: { Origin: `http://localhost:${port}` },
    });
    assert.equal(fromActivePort.status, 500);
    assert.equal((await fromActivePort.json()).error, 'test updater');
    const fromPreferredPort = await fetch(`http://127.0.0.1:${port}/api/update/install`, {
      method: 'POST',
      headers: { Origin: `http://localhost:${preferredPort}` },
    });
    assert.equal(fromPreferredPort.status, 403);
    await fromPreferredPort.text();
  } finally {
    if (server.exitCode === null && server.signalCode === null) {
      const exited = once(server, 'exit');
      server.kill();
      await exited;
    }
  }
});

async function readStartupStatus(file, child) {
  const deadline = Date.now() + 25000;
  do {
    const status = await fs.readFile(file, 'utf8').catch((error) => {
      if (error.code !== 'ENOENT') throw error;
      return '';
    });
    if (status.startsWith('ERROR') || status.endsWith(` ${child.pid}`)) return status;
    assert.equal(child.exitCode, null, 'James PDF exited before reporting a port');
    await delay(50);
  } while (Date.now() < deadline);
  assert.fail('James PDF did not report which port it bound');
}
