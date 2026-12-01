import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import type { ReactElement } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { transpileModule, ModuleKind, JsxEmit, ScriptTarget } from 'typescript';
import type { AccessState } from '../../src/api/access.ts';

const source = await readFile(new URL('../../src/components/AccessPanel.tsx', import.meta.url), 'utf8');
const compiled = transpileModule(source, {
  compilerOptions: { module: ModuleKind.CommonJS, jsx: JsxEmit.ReactJSX, target: ScriptTarget.ES2023 },
}).outputText;
const require = createRequire(import.meta.url);
const served = 'http://127.0.0.1:21843';
const refused: AccessState = {
  phase: 'unavailable', generation: 2, instanceId: 'AAAAAAAAAAAAAAAAAAAAAA', apiOrigin: served, capabilities: [],
  message: 'Hermes does not accept unlock requests from http://localhost:21843.', servedOrigin: served,
};

function render(state: AccessState): string {
  const imports: Record<string, unknown> = {
    react: { useState: (initial: unknown) => [initial, () => {}] },
    '../api/http': { access: { check: async () => {}, pair: async () => {}, cancel: () => {}, lock: async () => {} } },
    '../hooks/useAccess': { useAccess: () => state },
  };
  const exports: { AccessPanel?: () => ReactElement } = {};
  const load = (name: string) => {
    if (Object.hasOwn(imports, name)) return imports[name];
    if (name === 'react/jsx-runtime') return require(name);
    throw new Error(`Unexpected access panel dependency: ${name}`);
  };
  new Function('require', 'exports', compiled)(load, exports);
  return renderToStaticMarkup(exports.AccessPanel!());
}

test('origin refusal renders the served address as a link beside the reconnect control', () => {
  const html = render(refused);
  assert.match(html, /Hermes does not accept unlock requests from http:\/\/localhost:21843\./);
  assert.match(html, /open Hermes at <a href="http:\/\/127\.0\.0\.1:21843" class="underline font-mono">http:\/\/127\.0\.0\.1:21843<\/a>\./);
  assert.match(html, /<code>HERMES_ALLOWED_ORIGINS<\/code>/);
  assert.match(html, /<button>Reconnect<\/button>/);
});

test('other access failures render no served-address guidance', () => {
  const html = render({ ...refused, servedOrigin: undefined, message: 'Local access request failed. (HTTP 400)' });
  assert.match(html, /Local access request failed\. \(HTTP 400\)/);
  assert.doesNotMatch(html, /<a |HERMES_ALLOWED_ORIGINS|served-origin-guidance/);
});
