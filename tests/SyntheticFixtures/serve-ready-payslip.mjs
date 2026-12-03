// Isolated joint-consumer fixture. No configuration, source path or provider URL is accepted from callers.
//   node tests\SyntheticFixtures\serve-ready-payslip.mjs --verify [--build]
//   node tests\SyntheticFixtures\serve-ready-payslip.mjs --serve  [--build]
// --serve stdin commands (one per line, each runs once): "republish" (new generation of the FY2026 payslip) and
// "correct-metadata" (metadata-only edit of the FY2026 payslip through the real authenticated correction API).
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash, randomBytes, randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { existsSync } from 'node:fs';
import { access, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer, request as httpRequest } from 'node:http';
import { tmpdir } from 'node:os';
import { basename, delimiter, dirname, join } from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const args = process.argv.slice(2);
const wantBuild = args.includes('--build');
const [mode, ...extra] = args.filter(arg => arg !== '--build');
assert(process.platform === 'win32' && process.arch === 'x64', 'This fixture recipe is validated for Windows x64.');
if (!['--verify', '--serve'].includes(mode) || extra.length) {
  throw new Error('Use --verify (prove the contract, then stop) or --serve (prove it, then serve; stdin line "republish" '
    + 'publishes the correction, stdin line "correct-metadata" edits the FY2026 metadata; Ctrl+C, stdin EOF or ten '
    + 'minutes stops) with an optional --build.');
}
const repo = fileURLToPath(new URL('../../', import.meta.url));
const dll = join(repo, 'src', 'Hermes.Service', 'bin', 'Release', 'net9.0', 'Hermes.Service.dll');
const loopback = '127.0.0.1';
const sha = value => createHash('sha256').update(value, 'utf8').digest('hex');
const flip = hex => (hex[0] === '0' ? '1' : '0') + hex.slice(1);

// ─── Synthetic documents (the only data this fixture knows) ───────────────────
const person = { employee: 'Fixture Employee A', employer: 'Example Pty Ltd', currency: 'AUD' };
const payslip = (name, financialYear, fields) => {
  const text = ['Synthetic payslip for integration testing only',
    ...Object.entries(fields).map(([key, value]) => `${key}: ${value}`), ''].join('\n');
  const canonicalOf = (summary, shown) => JSON.stringify({ document_type: 'payslip', confidence: 0.93, summary, tags: [], fields: shown });
  return { name, financialYear, fields, text, canonical: canonicalOf('Synthetic fixture, not a model prediction', fields), canonicalOf };
};
const documents = [
  payslip('synthetic-fy2025-payslip.txt', 2025, { ...person, pay_date: '2025-03-15', period_start: '2025-03-01',
    period_end: '2025-03-14', gross_pay: 5000, tax_withheld: 1100, super_guarantee: 575, allowances: 150,
    fringe_benefits: 200, net_pay: 3900 }),
  payslip('synthetic-fy2026-payslip.txt', 2026, { ...person, pay_date: '2025-09-15', period_start: '2025-09-01',
    period_end: '2025-09-14', gross_pay: 5200, tax_withheld: 1150, super_guarantee: 598, allowances: 160,
    fringe_benefits: 210, net_pay: 4050 }),
];
// Synthetic correction of the FY2026 payslip: same source bytes, different publication. Not an accuracy claim.
const correctedFields = { ...documents[1].fields, fringe_benefits: 225 };
const republication = { name: documents[1].name, fields: correctedFields,
  canonical: documents[1].canonicalOf('Synthetic republication: fringe_benefits corrected', correctedFields) };
// Metadata-only edit of the FY2026 payslip: three of the four correctable columns, one transaction, category untouched.
// The API takes every value as a JSON string; the amount is stored in a REAL column and read back as a number.
// The amount is deliberately non-integer and differs from the payslip's gross_pay (5200): it is a metadata observation,
// not a financial fact, and a consumer must not treat it as one.
const baselineMetadata = { category: 'payslips', date: null, amount: null, vendor: null };
const metadataCorrection = {
  corrections: [
    { field: 'extracted_vendor', value: person.employer },
    { field: 'extracted_amount', value: '5200.50' },
    { field: 'extracted_date', value: documents[1].fields.pay_date },
  ],
  note: 'Synthetic metadata correction (fixture only)',
};
const correctedMetadata = { category: 'payslips', date: documents[1].fields.pay_date, amount: 5200.5, vendor: person.employer };
let expectedMetadata = baselineMetadata;
const australianFinancialYear = date => { const [year, month] = date.split('-').map(Number); return month >= 7 ? year + 1 : year; };

// ─── Process plumbing ─────────────────────────────────────────────────────────
const listen = async server => {
  server.listen(0, loopback);
  await once(server, 'listening');
  return server.address().port;
};
const close = server => new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
const stop = new AbortController();
process.once('SIGINT', () => stop.abort());
process.once('SIGTERM', () => stop.abort());
let root;
let port;
let env;
let child;
let exited;
let childError;
let recentLog = '';
let fatal;
const steps = [];
const step = name => steps.push(name);

async function run(command) {
  const proc = spawn(process.env.ComSpec ?? 'cmd.exe', ['/d', '/s', '/c', command],
    { cwd: repo, stdio: ['ignore', 2, 2], signal: stop.signal });
  const [code] = await once(proc, 'close');
  assert.equal(code, 0, `${command} exited ${code}`);
}

async function build() {
  const dist = join(repo, 'src', 'Hermes.Web', 'dist');
  if (!existsSync(join(dist, 'index.html')) || !existsSync(join(dist, 'asset-manifest.json'))) {
    await run('npm ci --prefix src\\Hermes.Web');
    await run('npm run build --prefix src\\Hermes.Web');
  }
  await run('dotnet build src\\Hermes.Service\\Hermes.Service.fsproj -c Release');
}

async function runHelper(action) {
  const output = dirname(dll);
  const native = join(output, 'runtimes', 'win-x64', 'native');
  const script = fileURLToPath(new URL('seed-ready-payslip.fsx', import.meta.url));
  const pathKey = Object.keys(env).find(key => key.toLowerCase() === 'path');
  const proc = spawn('dotnet', ['fsi', '--nologo', '--nowarn:3511', `--lib:${output}`, '--exec', script, action], {
    cwd: root, env: { ...env, [pathKey]: `${native}${delimiter}${env[pathKey]}` },
    stdio: ['ignore', 'pipe', 'inherit'], signal: stop.signal, timeout: 120_000 });
  let out = '';
  let helperError;
  proc.stdout.on('data', chunk => { out += chunk.toString(); });
  proc.once('error', error => { helperError = error; });
  const [code] = await once(proc, 'close');
  if (helperError) throw helperError;
  assert.equal(code, 0, `Offline ${action} helper failed; refusing to continue: ${out}`);
  return out;
}

function assertRunning() {
  stop.signal.throwIfAborted();
  if (childError) throw childError;
  assert(child.exitCode === null && child.signalCode === null, `Owned Service exited: ${recentLog}`);
}

function startService() {
  childError = undefined;
  recentLog = '';
  const proc = spawn('dotnet', [dll, '--control-stdin'], { env, cwd: root, stdio: ['pipe', 'pipe', 'pipe'] });
  child = proc;
  proc.on('error', error => { childError = error; });
  exited = new Promise(resolve => proc.once('close', (code, signal) => resolve({ code, signal })));
  for (const stream of [proc.stdout, proc.stderr]) {
    stream.on('data', chunk => { recentLog = (recentLog + chunk.toString()).slice(-4000); });
  }
}

async function stopService() {
  if (child.exitCode === null && child.signalCode === null) {
    child.stdin.end(); // --control-stdin treats EOF as a graceful shutdown.
    const kill = setTimeout(() => child.kill('SIGKILL'), 15_000);
    try { return await exited; } finally { clearTimeout(kill); }
  }
  return exited;
}

async function portClosed() {
  try { await fetch(`http://${loopback}:${port}/health`, { signal: AbortSignal.timeout(1000), redirect: 'error' }); return false; }
  catch (error) { return error.cause?.code === 'ECONNREFUSED'; }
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

// ─── MCP over loopback ────────────────────────────────────────────────────────
async function post(url, body) {
  assertRunning();
  const response = await fetch(`${url}/mcp`, { method: 'POST', redirect: 'error',
    headers: { 'Content-Type': 'application/json' }, signal: AbortSignal.timeout(3000), body: JSON.stringify({ jsonrpc: '2.0', id: 1, ...body }) });
  assert.equal(response.status, 200);
  const reply = await response.json();
  assert.equal(reply.jsonrpc, '2.0');
  assert.equal(reply.id, 1);
  return reply;
}

const callTool = (url, name, toolArgs) => post(url, { method: 'tools/call', params: { name, arguments: toolArgs } });

async function call(url, tool, toolArgs) {
  const reply = await callTool(url, tool, toolArgs);
  assert(!reply.error, `${tool}: ${JSON.stringify(reply)}`);
  return { isError: reply.result.isError === true, data: JSON.parse(reply.result.content[0].text) };
}

async function rpc(url, tool, toolArgs) {
  const { isError, data } = await call(url, tool, toolArgs);
  assert(!isError, `${tool}: ${JSON.stringify(data)}`);
  return data;
}

const ready = (url, since, limit) => rpc(url, 'hermes_list_ready_documents', limit ? { since_sequence: since, limit } : { since_sequence: since });
const shape = feed => feed.map(row => [row.sequence, row.document_id, row.publication_generation]);

function assertNoPaths(value) {
  const raw = JSON.stringify(value);
  for (const leak of ['savedPath', 'sourcePath', basename(root)]) assert(!raw.includes(leak), `Path leaked (${leak}): ${raw}`);
  assert(!/[A-Za-z]:[\\/]/.test(raw), `Drive path leaked: ${raw}`);
}

// ─── Real authenticated correction (Capability.Mutate) ───────────────────────
// The Service is the product binary with production auth. The only way to a Mutate credential is the shipped
// pairing protocol: this fixture creates a pairing, the owner CLI (`pair-ui`, owner control pipe, throwaway config
// dir + port) approves it, and the fixture exchanges it for a short-lived Bearer. Nothing is bypassed or enabled.
function httpJson(method, path, { headers = {}, body } = {}) {
  assertRunning();
  const payload = body === undefined ? undefined : JSON.stringify(body);
  return new Promise((resolve, reject) => {
    const req = httpRequest({ host: loopback, port, method, path, agent: false, timeout: 5000,
      headers: { ...(payload === undefined ? {} : { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(payload) }), ...headers } }, res => {
      const chunks = [];
      res.on('data', chunk => chunks.push(chunk));
      res.on('end', () => {
        const text = Buffer.concat(chunks).toString('utf8');
        let json;
        try { json = text ? JSON.parse(text) : undefined; } catch { json = undefined; }
        resolve({ status: res.statusCode, json });
      });
    });
    req.on('timeout', () => req.destroy(new Error(`${method} ${path} timed out`)));
    req.on('error', reject);
    req.end(payload);
  });
}

// Diagnostics never carry a body that could hold a credential: status and machine error code only.
const brief = reply => `HTTP ${reply.status} ${reply.json?.error ?? reply.json?.code ?? ''}`.trim();

async function ownerApprove(userCode) {
  const proc = spawn('dotnet', [dll, 'pair-ui', userCode, '--config-dir', join(root, 'config'), '--port', String(port)],
    { cwd: root, env, stdio: ['pipe', 'pipe', 'pipe'], signal: stop.signal, timeout: 60_000 });
  let log = '';
  let helperError;
  for (const stream of [proc.stdout, proc.stderr]) stream.on('data', chunk => { log = (log + chunk.toString()).slice(-1000); });
  proc.once('error', error => { helperError = error; });
  proc.stdin.end('YES\n');
  const [code] = await once(proc, 'close');
  if (helperError) throw helperError;
  assert.equal(code, 0, `Owner approval (pair-ui) exited ${code}: ${log}`);
}

async function openMutateSession() {
  const origin = `http://${loopback}:${port}`;
  const status = await httpJson('GET', '/api/access');
  assert(status.status === 200 && status.json.state === 'anonymous', `Unexpected access status: ${brief(status)}`);
  const verifier = randomBytes(32).toString('base64url');
  const challenge = createHash('sha256').update(verifier, 'utf8').digest('base64url');
  const created = await httpJson('POST', '/api/access/pairings', { headers: { Origin: origin },
    body: { version: 1, instanceId: status.json.instanceId, challenge, requestedCapabilities: ['mutate'] } });
  assert.equal(created.status, 201, `Pairing was not created: ${brief(created)}`);
  await ownerApprove(created.json.userCode);
  const exchange = () => httpJson('POST', `/api/access/pairings/${created.json.pairingId}/exchange`, { headers: { Origin: origin },
    body: { version: 1, instanceId: status.json.instanceId, verifier } });
  const deadline = Date.now() + 30_000;
  for (let reply = await exchange(); ; reply = await exchange()) {
    if (reply.status === 201) {
      assert.equal(reply.json.tokenType, 'Bearer');
      assert.deepEqual(reply.json.capabilities, ['mutate']);
      return { headers: { Authorization: `Bearer ${reply.json.accessToken}` }, capabilities: reply.json.capabilities };
    }
    assert(reply.status === 202 && Date.now() < deadline, `Pairing exchange failed: ${brief(reply)}`);
    await delay(500);
  }
}

const resolveNow = (url, reference) => rpc(url, 'hermes_resolve_evidence', reference);

// Edits the metadata of the FY2026 payslip through POST /api/documents/{id}/correct and proves that nothing but
// effectiveMetadata moved: same tuple, same canonical publication, same feed, no new ready row.
async function correctMetadata(url, live) {
  const { reference, other } = live;
  const path = `/api/documents/${reference.document_id}/correct`;
  const resolvedBefore = await resolveNow(url, reference);
  assert.equal(resolvedBefore.status, 'resolved');
  assert.deepEqual(resolvedBefore.effectiveMetadata, expectedMetadata);
  assert.notDeepEqual(expectedMetadata, correctedMetadata, 'The metadata correction was already applied');
  const documentBefore = await rpc(url, 'hermes_get_comprehension', { document_id: reference.document_id });
  const feedBefore = await ready(url, 0, 100);

  const anonymous = await httpJson('POST', path, { body: metadataCorrection });
  assert.equal(anonymous.status, 401, `Anonymous correction must be refused: ${brief(anonymous)}`);
  assert.deepEqual((await resolveNow(url, reference)).effectiveMetadata, expectedMetadata);

  const session = await openMutateSession();
  const corrected = await httpJson('POST', path, { headers: session.headers, body: metadataCorrection });
  assert.equal(corrected.status, 200, `Correction failed: ${brief(corrected)}`);
  assert.deepEqual(corrected.json, { corrected: true });
  const revoked = await httpJson('DELETE', '/api/access/session', { headers: session.headers });
  assert.equal(revoked.status, 204, `Session was not revoked: ${brief(revoked)}`);
  const reused = await httpJson('POST', path, { headers: session.headers, body: metadataCorrection });
  assert.equal(reused.status, 401, `A revoked credential must be refused: ${brief(reused)}`);

  const resolvedAfter = await resolveNow(url, reference);
  assert.equal(resolvedAfter.status, 'resolved');
  assert.deepEqual(resolvedAfter.effectiveMetadata, correctedMetadata);
  assert.deepEqual({ ...resolvedAfter, effectiveMetadata: undefined }, { ...resolvedBefore, effectiveMetadata: undefined });
  assert.equal(resolvedAfter.archiveId, reference.archive_id);
  assert.deepEqual({ archiveId: resolvedAfter.archiveId, documentId: resolvedAfter.documentId, publicationGeneration: resolvedAfter.publicationGeneration,
    sourceSha256: resolvedAfter.sourceSha256, publicationSha256: resolvedAfter.publicationSha256 }, currentOf(reference));
  const documentAfter = await rpc(url, 'hermes_get_comprehension', { document_id: reference.document_id });
  assert.deepEqual({ ...documentAfter, effectiveMetadata: undefined }, { ...documentBefore, effectiveMetadata: undefined });
  assert.deepEqual(documentAfter.effectiveMetadata, correctedMetadata);
  assert.equal(documentAfter.comprehension.fields.gross_pay, documents[1].fields.gross_pay, 'The raw publication gross_pay must not move');
  assert(!Number.isInteger(documentAfter.effectiveMetadata.amount) && documentAfter.effectiveMetadata.amount !== documentAfter.comprehension.fields.gross_pay,
    'The metadata amount is a non-integer observation, distinct from gross_pay');
  const feedAfter = await ready(url, 0, 100);
  assert.deepEqual(feedAfter, feedBefore, 'A metadata-only edit must not add or change a ready row');
  assert.deepEqual((await resolveNow(url, other)).effectiveMetadata, baselineMetadata, 'The other payslip must be untouched');
  assertNoPaths(resolvedAfter);
  expectedMetadata = correctedMetadata;
  step('metadata correction: anonymous POST is 401; owner-approved Mutate session edits effectiveMetadata only; '
    + 'tuple, canonical publication and feed are unchanged; revoked credential is 401');
  return { documentId: reference.document_id, request: metadataCorrection, reply: corrected.json, reference,
    before: resolvedBefore.effectiveMetadata, after: resolvedAfter.effectiveMetadata, feed: feedAfter };
}

// ─── Contract proofs ──────────────────────────────────────────────────────────
async function verifyTools(url) {
  const listing = await post(url, { method: 'tools/list' });
  const tools = new Map(listing.result.tools.map(tool => [tool.name, tool]));
  for (const name of ['hermes_list_ready_documents', 'hermes_get_comprehension', 'hermes_get_archive_identity', 'hermes_resolve_evidence']) {
    assert(tools.has(name), `${name} is not advertised: rebuild the Service with --build`);
    assert.equal(tools.get(name).annotations?.readOnlyHint, true, `${name} must be read-only`);
  }
  step('tools/list advertises the four read-only tools');
}

async function verifyIdentity(url) {
  const identity = await rpc(url, 'hermes_get_archive_identity', {});
  assert.equal(identity.status, 'available');
  assert.match(identity.archiveId, /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/);
  assert.deepEqual(await rpc(url, 'hermes_get_archive_identity', {}), identity);
  step('archive id is a stable UUID');
  return identity.archiveId;
}

async function verifyFeed(url) {
  const first = await ready(url, 0, 1);
  assert.equal(first.length, 1);
  const second = await ready(url, first[0].sequence, 1);
  assert.equal(second.length, 1);
  assert.deepEqual(await ready(url, second[0].sequence), []);
  const feed = [...first, ...second];
  assert.deepEqual(feed, await ready(url, 0, 100));
  assert.deepEqual(shape(feed).map(([sequence, , generation]) => [sequence, generation]), [[1, 0], [2, 0]]);
  assert(feed[0].document_id < feed[1].document_id);
  step('ready feed pages in sequence order and ends empty');
  return feed;
}

const referenceOf = (archiveId, row, data) => ({ archive_id: archiveId, document_id: row.document_id,
  publication_generation: row.publication_generation, source_sha256: data.source.sha256, publication_sha256: data.publicationSha256 });
const currentOf = reference => ({ archiveId: reference.archive_id, documentId: reference.document_id,
  publicationGeneration: reference.publication_generation, sourceSha256: reference.source_sha256,
  publicationSha256: reference.publication_sha256 });

async function verifyDocument(url, archiveId, row, spec) {
  const data = await rpc(url, 'hermes_get_comprehension', { document_id: row.document_id });
  assert.equal(data.status, 'available');
  assert.equal(data.source.documentId, row.document_id);
  assert.equal(data.publicationGeneration, row.publication_generation);
  assert.equal(data.source.sha256, sha(spec.text));
  assert.equal(data.publicationSha256, sha(spec.canonical));
  assert.equal(data.comprehension.document_type, 'payslip');
  assert.deepEqual(data.comprehension.fields, spec.fields);
  assert.equal(australianFinancialYear(data.comprehension.fields.pay_date), spec.financialYear);
  for (const key of ['super_guarantee', 'allowances', 'fringe_benefits']) assert(data.comprehension.fields[key] > 0, `${key} must be nonzero`);
  assert.equal((await rpc(url, 'hermes_get_document_content', { document_id: row.document_id, format: 'raw' })).content, spec.text);
  const reference = referenceOf(archiveId, row, data);
  const resolved = await rpc(url, 'hermes_resolve_evidence', reference);
  assert.equal(resolved.status, 'resolved');
  assert.deepEqual({ archiveId: resolved.archiveId, documentId: resolved.documentId, publicationGeneration: resolved.publicationGeneration,
    sourceSha256: resolved.sourceSha256, publicationSha256: resolved.publicationSha256 }, currentOf(reference));
  assert.equal(resolved.document.originalName, spec.name);
  assert.equal(resolved.document.sourceType, 'watched_folder');
  assert.deepEqual(resolved.effectiveMetadata, baselineMetadata);
  assertNoPaths(resolved);
  return { reference, comprehension: data.comprehension };
}

async function verifyMismatches(url, reference) {
  const cases = [
    ['publication_generation', { ...reference, publication_generation: reference.publication_generation + 1 }, ['publication_generation']],
    ['source_sha256', { ...reference, source_sha256: flip(reference.source_sha256) }, ['source_sha256']],
    ['publication_sha256', { ...reference, publication_sha256: flip(reference.publication_sha256) }, ['publication_sha256']],
  ];
  for (const [label, tampered, mismatched] of cases) {
    const { isError, data } = await call(url, 'hermes_resolve_evidence', tampered);
    assert(isError && data.status === 'mismatch', `${label}: ${JSON.stringify(data)}`);
    assert.deepEqual(data.mismatched, mismatched);
    assert.deepEqual(data.current, currentOf(reference));
    assertNoPaths(data);
  }
  const foreign = await call(url, 'hermes_resolve_evidence', { ...reference, archive_id: randomUUID() });
  assert(foreign.isError && foreign.data.status === 'archive_mismatch' && foreign.data.archiveId === reference.archive_id);
  const unknown = await call(url, 'hermes_resolve_evidence', { ...reference, document_id: 9999 });
  assert(unknown.isError && unknown.data.status === 'missing');
  const protocol = await callTool(url, 'hermes_resolve_evidence', { ...reference, source_sha256: 'abc' });
  assert.equal(protocol.error?.code, -32602);
  step('tampered archive, generation, digests, unknown document and malformed digest are rejected');
}

async function verifyInitial(url) {
  await verifyTools(url);
  const archiveId = await verifyIdentity(url);
  const feed = await verifyFeed(url);
  const evidence = [];
  for (const [index, spec] of documents.entries()) evidence.push(await verifyDocument(url, archiveId, feed[index], spec));
  step('both payslips: digests, fields, FY dates, nonzero super/allowances/fringe and raw source verified');
  await verifyMismatches(url, evidence[1].reference);
  return { archiveId, feed, evidence };
}

async function republish(url, initial) {
  const { archiveId, feed, evidence } = initial;
  const target = feed[1];
  const helper = JSON.parse(await runHelper('republish')).republished;
  assert.deepEqual(helper, { documentId: target.document_id, publicationGeneration: 1 });
  const advanced = await ready(url, feed[1].sequence);
  assert.deepEqual(shape(advanced), [[3, target.document_id, 1]]);
  const replay = await ready(url, 0, 100);
  assert.deepEqual(shape(replay), [[1, feed[0].document_id, 0], [3, target.document_id, 1]]);
  const data = await rpc(url, 'hermes_get_comprehension', { document_id: target.document_id });
  assert.equal(data.generation, 1);
  assert.equal(data.publicationGeneration, 1);
  assert.equal(data.source.sha256, evidence[1].reference.source_sha256);
  assert.equal(data.publicationSha256, sha(republication.canonical));
  assert.notEqual(data.publicationSha256, evidence[1].reference.publication_sha256);
  assert.deepEqual(data.comprehension.fields, republication.fields);
  const reference = referenceOf(archiveId, advanced[0], data);
  const stale = await call(url, 'hermes_resolve_evidence', evidence[1].reference);
  assert(stale.isError && stale.data.status === 'mismatch');
  assert.deepEqual(stale.data.mismatched, ['publication_generation', 'publication_sha256']);
  assert.deepEqual(stale.data.current, currentOf(reference));
  const current = await rpc(url, 'hermes_resolve_evidence', reference);
  assert.equal(current.status, 'resolved');
  assert.deepEqual(current.effectiveMetadata, expectedMetadata, 'Republication must not reset or invent metadata');
  assert.deepEqual((await rpc(url, 'hermes_resolve_evidence', evidence[0].reference)).effectiveMetadata, baselineMetadata);
  step('republication: new generation, new publication digest, later ready sequence, old tuple is a mismatch');
  return { feed: replay, reference, previous: evidence[1].reference };
}

async function verifyRestart(url, archiveId, replayed) {
  const first = await stopService();
  assert.equal(first.code, 0, `Service did not stop gracefully: ${JSON.stringify(first)}`);
  startService();
  await waitForIdentity(url);
  assert.equal(await verifyIdentity(url), archiveId);
  assert.deepEqual(await ready(url, 0, 100), replayed.feed);
  const restored = await rpc(url, 'hermes_resolve_evidence', replayed.reference);
  assert.equal(restored.status, 'resolved');
  assert.deepEqual(restored.effectiveMetadata, expectedMetadata);
  step('restart keeps the archive id, the ready feed, the republished reference and the corrected metadata');
  return first;
}

// ─── Lifecycle ────────────────────────────────────────────────────────────────
async function prepare() {
  const reservation = createServer();
  port = await listen(reservation);
  await close(reservation);
  assert(![21740, 21741, 21742].includes(port), 'Refusing a production/dev port');
  root = await mkdtemp(join(tmpdir(), 'hermes-joint-payslip-'));
  const config = join(root, 'config');
  const sources = join(root, 'archive', 'local');
  await Promise.all([mkdir(config), mkdir(sources, { recursive: true })]);
  const yaml = `archive_dir: ${JSON.stringify(join(root, 'archive'))}\naccounts: []\nwatch_folders: []\n`
    + `sync_interval_minutes: 60\nollama:\n  enabled: false\n  base_url: http://${loopback}:0\n`;
  const configPath = join(config, 'config.yaml');
  await writeFile(configPath, yaml, { flag: 'wx' });
  assert.equal(await readFile(configPath, 'utf8'), yaml);
  for (const spec of documents) await writeFile(join(sources, spec.name), spec.text, { flag: 'wx' });
  await writeFile(join(root, 'plan.json'), JSON.stringify({
    documents: documents.map(({ name, canonical }) => ({ name, canonical })),
    republication: { name: republication.name, canonical: republication.canonical } }), { flag: 'wx' });
  await writeFile(join(root, '.hermes-joint-fixture'), 'Hermes synthetic MCP payslip v2', { flag: 'wx' });
  env = Object.fromEntries(Object.entries(process.env)
    .filter(([key]) => /^(path|systemroot|windir|dotnet_root|programfiles|comspec)$/i.test(key)));
  Object.assign(env, { HOME: root, USERPROFILE: root, APPDATA: root, LOCALAPPDATA: root, TMP: root, TEMP: root,
    HERMES_CONFIG_DIR: config, HERMES_PORT: String(port), HERMES_MCP_MUTATIONS: 'false',
    HERMES_ALLOWED_ORIGINS: '', NO_PROXY: loopback, DOTNET_CLI_HOME: root, DOTNET_CLI_TELEMETRY_OPTOUT: '1',
    DOTNET_GENERATE_ASPNET_CERTIFICATE: 'false', DOTNET_ADD_GLOBAL_TOOLS_TO_PATH: 'false', DOTNET_NOLOGO: '1',
    DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE: 'true' });
}

async function serve(url, initial) {
  console.log('Synthetic fixture ready for Osprey. Stdin commands (each runs once): "republish" publishes the FY2026 correction as '
    + 'generation 1; "correct-metadata" edits its metadata only. Ctrl+C, stdin EOF or ten minutes stops it.');
  const live = { archiveId: initial.archiveId, reference: initial.evidence[1].reference, other: initial.evidence[0].reference };
  const commands = {
    republish: async () => {
      const { feed, reference, previous } = await republish(url, initial);
      live.reference = reference;
      return { event: 'republished', feed: shape(feed), reference, previous };
    },
    'correct-metadata': async () => {
      const done = await correctMetadata(url, live);
      return { event: 'metadata-corrected', documentId: done.documentId, request: done.request, reply: done.reply,
        reference: done.reference, before: done.before, after: done.after, feed: shape(done.feed) };
    },
  };
  const seen = new Set();
  let pending = Promise.resolve();
  const lines = createInterface({ input: process.stdin });
  lines.on('line', line => {
    const command = line.trim();
    if (!Object.hasOwn(commands, command)) return;
    if (seen.has(command)) { console.log(JSON.stringify({ event: `${command}-ignored`, reason: 'already applied' })); return; }
    seen.add(command);
    pending = pending.then(async () => console.log(JSON.stringify(await commands[command]())))
      .catch(error => { fatal = error; stop.abort(); });
  });
  lines.on('close', () => { pending.finally(() => stop.abort()); });
  try {
    await Promise.race([
      delay(600_000, undefined, { signal: stop.signal, ref: false }),
      exited.then(() => { throw new Error(`Owned Service exited unexpectedly: ${recentLog}`); }),
    ]);
  } finally { lines.close(); }
}

let stopped;
let failed = false;
try {
  await access(dll).catch(() => assert(wantBuild, `Missing ${dll}. Re-run with --build, or run: npm ci --prefix src/Hermes.Web; `
    + 'npm run build --prefix src/Hermes.Web; dotnet build src/Hermes.Service/Hermes.Service.fsproj -c Release'));
  if (wantBuild) await build();
  await prepare();
  await runHelper('seed');
  stop.signal.throwIfAborted();
  startService();
  const url = `http://${loopback}:${port}`;
  await waitForIdentity(url);
  const initial = await verifyInitial(url);
  console.log(JSON.stringify({ endpoint: `${url}/mcp`, archiveId: initial.archiveId, feed: shape(initial.feed),
    documents: documents.map((spec, index) => ({ name: spec.name, financialYear: spec.financialYear, reference: initial.evidence[index].reference })) }));
  if (mode === '--serve') await serve(url, initial);
  else {
    const corrected = await correctMetadata(url, { archiveId: initial.archiveId, reference: initial.evidence[1].reference, other: initial.evidence[0].reference });
    const after = await republish(url, initial);
    stopped = await verifyRestart(url, initial.archiveId, after);
    console.log(JSON.stringify({ metadataCorrected: { documentId: corrected.documentId, request: corrected.request, reply: corrected.reply,
      reference: corrected.reference, before: corrected.before, after: corrected.after, feed: shape(corrected.feed) },
      republished: { feed: shape(after.feed), previous: after.previous, current: after.reference }, steps }));
  }
} catch (error) {
  failed = !stop.signal.aborted || Boolean(fatal);
  if (failed) console.error(fatal ?? error);
} finally {
  stopped = child ? await stopService() : stopped;
  if (root) await rm(root, { recursive: true, maxRetries: 3 });
  const teardown = { serviceExit: stopped, tempRootRemoved: root ? !existsSync(root) : true, portClosed: port ? await portClosed() : true };
  console.log(JSON.stringify({ teardown }));
  if (failed || !teardown.tempRootRemoved || !teardown.portClosed || (stopped && stopped.code !== 0)) process.exitCode = 1;
}
