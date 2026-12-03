// Isolated joint-consumer fixture. No configuration, source path or provider URL is accepted from callers.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { once } from 'node:events';
import { access, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { delimiter, dirname, join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const [mode, ...extra] = process.argv.slice(2);
assert(process.platform === 'win32' && process.arch === 'x64', 'This fixture recipe is validated for Windows x64.');
if (!['--verify', '--serve'].includes(mode) || extra.length) {
  throw new Error('Use --verify (check then stop) or --serve (check then serve for ten minutes).');
}
const dll = fileURLToPath(new URL('../../src/Hermes.Service/bin/Release/net9.0/Hermes.Service.dll', import.meta.url));
await access(dll);
const name = 'synthetic-fy2026-payslip.txt';
const fields = {
  employee: 'Fixture Employee A', employer: 'Fixture Employer A', pay_date: '2026-03-15',
  gross_pay: 125, tax_withheld: 25, super_guarantee: 0, currency: 'AUD',
};
const text = ['Synthetic payslip for integration testing only',
  ...Object.entries(fields).map(([key, value]) => `${key}: ${value}`), ''].join('\n');
const canonical = JSON.stringify({ document_type: 'payslip', confidence: 1,
  summary: 'Synthetic fixture, not a model prediction', tags: [], fields });
const sha = value => createHash('sha256').update(value, 'utf8').digest('hex');
const loopback = '127.0.0.1';
const listen = async server => {
  server.listen(0, loopback);
  await once(server, 'listening');
  return server.address().port;
};
const close = server => new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()));

const root = await mkdtemp(join(tmpdir(), 'hermes-joint-payslip-'));
const archive = join(root, 'archive');
const config = join(root, 'config');
const stop = new AbortController();
process.once('SIGINT', () => stop.abort());
process.once('SIGTERM', () => stop.abort());
let child;
let exited;
let childError;
let recentLog = '';

function assertRunning() {
  stop.signal.throwIfAborted();
  if (childError) throw childError;
  assert(child.exitCode === null && child.signalCode === null, `Owned Service exited: ${recentLog}`);
}

async function rpc(url, tool, args) {
  assertRunning();
  const response = await fetch(`${url}/mcp`, { method: 'POST', redirect: 'error',
    headers: { 'Content-Type': 'application/json' }, signal: AbortSignal.timeout(3000),
    body: JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: tool, arguments: args } }) });
  assert.equal(response.status, 200);
  const reply = await response.json();
  assert.equal(reply.jsonrpc, '2.0');
  assert.equal(reply.id, 1);
  assert(!reply.error && !reply.result?.isError, `${tool}: ${JSON.stringify(reply)}`);
  return JSON.parse(reply.result.content[0].text);
}

async function waitForIdentity(url) {
  const deadline = Date.now() + 30_000;
  while (Date.now() < deadline) {
    assertRunning();
    let response;
    try { response = await fetch(`${url}/health`, { signal: AbortSignal.timeout(1000), redirect: 'error' }); }
    catch (error) {
      if (error.cause?.code !== 'ECONNREFUSED') throw error;
      await delay(100);
      continue;
    }
    assert.equal(response.status, 200);
    const health = await response.json();
    assert.equal(health.service, 'hermes');
    assert.equal(health.processId, child.pid, 'Refusing a listener other than the owned Service');
    return;
  }
  throw new Error(`Owned Service did not become healthy: ${recentLog}`);
}

async function verifyPublication(url) {
  const page = await rpc(url, 'hermes_list_ready_documents', { since_sequence: 0, limit: 2 });
  assert.equal(page.length, 1);
  const [row] = page;
  const args = { document_id: row.document_id };
  const data = await rpc(url, 'hermes_get_comprehension', args);
  assert.equal(data.status, 'available');
  assert.equal(data.source.documentId, row.document_id);
  assert.equal(data.publicationGeneration, row.publication_generation);
  assert.equal(data.source.sha256, sha(text));
  assert.equal(data.publicationSha256, sha(canonical));
  assert.equal(data.comprehension.document_type, 'payslip');
  assert.deepEqual(data.comprehension.fields, fields);
  assert.equal((await rpc(url, 'hermes_get_document_content', { ...args, format: 'raw' })).content, text);
  assert.deepEqual(await rpc(url, 'hermes_list_ready_documents', { since_sequence: row.sequence }), []);
  return { candidate: row, sourceSha256: data.source.sha256, publicationSha256: data.publicationSha256, comprehension: data.comprehension,
    fixtureOnlyPersonMap: { 'Fixture Employee A': 'fixture-person-a' } };
}

try {
  const reservation = createServer();
  const port = await listen(reservation);
  await close(reservation);
  assert(![21740, 21741, 21742].includes(port), 'Refusing a production/dev port');
  const sources = join(archive, 'local');
  await Promise.all([mkdir(config), mkdir(sources, { recursive: true })]);
  const yaml = `archive_dir: ${JSON.stringify(archive)}\naccounts: []\nwatch_folders: []\n`
    + `sync_interval_minutes: 60\nollama:\n  enabled: false\n  base_url: http://${loopback}:0\n`;
  const configPath = join(config, 'config.yaml');
  await writeFile(configPath, yaml, { flag: 'wx' });
  assert.equal(await readFile(configPath, 'utf8'), yaml);
  await writeFile(join(sources, name), text, { flag: 'wx' });
  await writeFile(join(root, 'canonical.json'), canonical, { flag: 'wx' });
  await writeFile(join(root, '.hermes-joint-fixture'), 'Hermes synthetic MCP payslip v1', { flag: 'wx' });

  const env = Object.fromEntries(Object.entries(process.env)
    .filter(([key]) => /^(path|systemroot|windir|dotnet_root|programfiles|comspec)$/i.test(key)));
  Object.assign(env, { HOME: root, USERPROFILE: root, APPDATA: root, LOCALAPPDATA: root, TMP: root, TEMP: root,
    HERMES_CONFIG_DIR: config, HERMES_PORT: String(port), HERMES_MCP_MUTATIONS: 'false',
    HERMES_ALLOWED_ORIGINS: '', NO_PROXY: loopback, DOTNET_CLI_HOME: root, DOTNET_CLI_TELEMETRY_OPTOUT: '1',
    DOTNET_GENERATE_ASPNET_CERTIFICATE: 'false', DOTNET_ADD_GLOBAL_TOOLS_TO_PATH: 'false', DOTNET_NOLOGO: '1',
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE: 'true' });
  const output = dirname(dll);
  const native = join(output, 'runtimes', 'win-x64', 'native');
  const script = fileURLToPath(new URL('seed-ready-payslip.fsx', import.meta.url));
  const pathKey = Object.keys(env).find(key => key.toLowerCase() === 'path');
  const seed = spawn('dotnet', ['fsi', '--nologo', `--lib:${output}`, '--exec', script], {
    cwd: root, env: { ...env, [pathKey]: `${native}${delimiter}${env[pathKey]}` },
    stdio: ['ignore', 'inherit', 'inherit'], signal: stop.signal, timeout: 60_000 });
  let seedError;
  seed.once('error', error => { seedError = error; });
  const seedExit = await new Promise(resolve => seed.once('close', resolve));
  if (seedError) throw seedError;
  assert.equal(seedExit, 0, 'Offline seed failed; refusing to launch Service');
  stop.signal.throwIfAborted();
  child = spawn('dotnet', [dll, '--control-stdin'], { env, cwd: root, stdio: ['pipe', 'pipe', 'pipe'] });
  child.on('error', error => { childError = error; });
  exited = new Promise(resolve => child.once('close', resolve));
  for (const stream of [child.stdout, child.stderr]) {
    stream.on('data', chunk => { recentLog = (recentLog + chunk.toString()).slice(-4000); });
  }
  const url = `http://${loopback}:${port}`;
  await waitForIdentity(url);
  const evidence = await verifyPublication(url);
  console.log(JSON.stringify({ endpoint: `${url}/mcp`, ...evidence }));
  if (mode === '--serve') {
    console.log('Synthetic fixture ready for Osprey. Ctrl+C, stdin EOF or ten minutes stops it.');
    process.stdin.once('end', () => stop.abort());
    process.stdin.resume();
    try {
      await Promise.race([
        delay(600_000, undefined, { signal: stop.signal, ref: false }),
        exited.then(() => { throw new Error(`Owned Service exited unexpectedly: ${recentLog}`); }),
      ]);
    } finally { process.stdin.pause(); }
  }
} catch (error) {
  if (!stop.signal.aborted) throw error;
} finally {
  if (child && child.exitCode === null && child.signalCode === null && child.pid) {
    child.stdin.end(); // --control-stdin treats EOF as a graceful shutdown.
    const kill = setTimeout(() => child.kill('SIGKILL'), 15_000);
    try { await exited; } finally { clearTimeout(kill); }
  }
  await rm(root, { recursive: true, maxRetries: 3 });
}
