# React + TypeScript + Vite

## Local HTTP access

The canonical UI follows [design 32](../../.project/design/32-local-http-access.md).
`src/api/access.ts` owns the memory-only session and pairing verifier. All API
callers, including chat and original-file previews, use the shared transport.
Reloading an ordinary browser tab locks it; credentials never enter URLs,
cookies, storage, query keys, or the native bridge.

Archive browsing, keyword search, and search-only chat remain anonymous.
Configuration reads require `config.read`, mutations require `mutate`, and
AI chat or semantic/hybrid search requires `model.invoke`. Locked controls
explain the missing permission. Lock, expiry, and instance changes cancel
requests and clear query/editor state; mutations are never replayed automatically.

Choose **Unlock Hermes**, then approve the displayed code from a foreground
terminal running as the same OS owner:

```text
Hermes.Service pair-ui CODE --config-dir SAME-ABSOLUTE-CONFIG-DIRECTORY --port SELECTED-PORT
```

Confirm the displayed browser origin, API audience, and permissions. Windows
Tray instead approves through its owned-process/current-navigation handshake;
the browser still performs the verifier exchange. Browser fallback requires
foreground approval and exports no credential.

The Vite proxy uses relative `/api/` transport and the development audience
`http://127.0.0.1:21742`. Explicit previews can select `VITE_HERMES_API_AUDIENCE`;
direct transport uses `VITE_HERMES_API_ORIGIN`, which must match the audience.
The Service must allow the actual preview origin. The transport rejects external
and MCP targets, redirects, and caller-supplied Authorization.

Original PDF/raster previews use cancellable, instance-bound reads and owned blob
URLs. Navigation and access changes revoke them. MIME/signature checks reject
HTML/SVG or mismatched files; PDF previews include a download fallback.

### Auth validation

Run `npm run lint`, `npm run test:unit`, `npm run build`,
`npm run test:reproducible`, and `npm run test:discovery`. Then run `npm test`
against the Release Service, or set `HERMES_TEST_SERVICE_DLL` to a published DLL.
The harness uses disposable synthetic config/archive data, a local fake provider,
and non-production ports. `tests/owner.ts` validates the harness ownership marker
and invokes the real `pair-ui` CLI; it never mints authority over HTTP.

The original browser suites remain alongside pairing, denial, lock, expiry,
restart, and generation-fenced preview cases. Playwright traces are disabled
because they persist Authorization headers and pairing proofs. Browser-clock
tests do not establish server expiry; backend and native gates cover that boundary.

This template provides a minimal setup to get React working in Vite with HMR and some ESLint rules.

Currently, two official plugins are available:

- [@vitejs/plugin-react](https://github.com/vitejs/vite-plugin-react/blob/main/packages/plugin-react) uses [Oxc](https://oxc.rs)
- [@vitejs/plugin-react-swc](https://github.com/vitejs/vite-plugin-react/blob/main/packages/plugin-react-swc) uses [SWC](https://swc.rs/)

## React Compiler

The React Compiler is not enabled on this template because of its impact on dev & build performances. To add it, see [this documentation](https://react.dev/learn/react-compiler/installation).

## Expanding the ESLint configuration

If you are developing a production application, we recommend updating the configuration to enable type-aware lint rules:

```js
export default defineConfig([
  globalIgnores(['dist']),
  {
    files: ['**/*.{ts,tsx}'],
    extends: [
      // Other configs...

      // Remove tseslint.configs.recommended and replace with this
      tseslint.configs.recommendedTypeChecked,
      // Alternatively, use this for stricter rules
      tseslint.configs.strictTypeChecked,
      // Optionally, add this for stylistic rules
      tseslint.configs.stylisticTypeChecked,

      // Other configs...
    ],
    languageOptions: {
      parserOptions: {
        project: ['./tsconfig.node.json', './tsconfig.app.json'],
        tsconfigRootDir: import.meta.dirname,
      },
      // other options...
    },
  },
])
```

You can also install [eslint-plugin-react-x](https://github.com/Rel1cx/eslint-react/tree/main/packages/plugins/eslint-plugin-react-x) and [eslint-plugin-react-dom](https://github.com/Rel1cx/eslint-react/tree/main/packages/plugins/eslint-plugin-react-dom) for React-specific lint rules:

```js
// eslint.config.js
import reactX from 'eslint-plugin-react-x'
import reactDom from 'eslint-plugin-react-dom'

export default defineConfig([
  globalIgnores(['dist']),
  {
    files: ['**/*.{ts,tsx}'],
    extends: [
      // Other configs...
      // Enable lint rules for React
      reactX.configs['recommended-typescript'],
      // Enable lint rules for React DOM
      reactDom.configs.recommended,
    ],
    languageOptions: {
      parserOptions: {
        project: ['./tsconfig.node.json', './tsconfig.app.json'],
        tsconfigRootDir: import.meta.dirname,
      },
      // other options...
    },
  },
])
```
