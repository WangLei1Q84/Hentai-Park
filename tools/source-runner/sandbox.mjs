// Reuse the production QuickJS worker. No plugin code is evaluated by Node/V8.
import {build} from 'esbuild';
import {spawn} from 'node:child_process';
import {mkdir, copyFile} from 'node:fs/promises';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {declaredDomains, inDomains, validateResource} from './network.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const output = path.join(here, 'node_modules', '.park-sandbox');
let workerBuild;

async function buildWorker(repoRoot) {
  await mkdir(output, {recursive: true});
  await build({
    entryPoints: [path.join(repoRoot, 'clients/web/apps/source-runner/src/index.ts')],
    alias: {
      '@hentai-park/source-contract': path.join(repoRoot, 'clients/web/packages/source-contract/src/index.ts'),
      '@hentai-park/source-runtime': path.join(repoRoot, 'clients/web/packages/source-runtime/src/index.ts'),
    },
    bundle: true, platform: 'node', format: 'esm', external: ['quickjs-emscripten'],
    outfile: path.join(output, 'worker.mjs'), logLevel: 'warning',
  });
  await build({
    stdin: {
      contents: "import URL from 'core-js-pure/actual/url/index.js'; import URLSearchParams from 'core-js-pure/actual/url-search-params/index.js'; import {DOMParser} from 'linkedom/worker'; Object.assign(globalThis,{URL,URLSearchParams,DOMParser});",
      resolveDir: here, sourcefile: 'runtime-polyfills.js',
    },
    bundle: true, platform: 'browser', format: 'iife',
    outfile: path.join(output, 'polyfills.js'), logLevel: 'warning',
  });
  await copyFile(path.join(repoRoot, 'assets/runtime/park_runtime.js'), path.join(output, 'park_runtime.js'));
}

export async function loadIsolatedSource({repoRoot, plugin, state, native}) {
  workerBuild ??= buildWorker(repoRoot);
  await workerBuild;
  const child = spawn(process.execPath, [
    '--permission', `--allow-fs-read=${path.join(here, 'node_modules')}`,
    `--allow-fs-read=${plugin}`, '--max-old-space-size=512',
    path.join(output, 'worker.mjs'), '--plugin', plugin,
    '--runtime', path.join(output, 'park_runtime.js'),
  ], {env: {NODE_ENV: 'production'}, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true});
  // Pending RPC timers keep the process alive during work. An unused developer
  // handle must not prevent Node from exiting and closing the worker's stdin.
  child.unref();
  for (const pipe of [child.stdin, child.stdout, child.stderr]) pipe.unref?.();
  child.stderr.resume();
  const pending = new Map();
  let sequence = 0, buffer = '', manifest, domains, stopped = false;
  const error = code => Object.assign(new Error('隔离插件调用失败'), {code});
  const send = message => {
    if (!stopped && !child.stdin.destroyed) child.stdin.write(JSON.stringify(message) + '\n');
  };
  const close = () => {
    if (stopped) return;
    stopped = true;
    child.kill();
    for (const {reject, timer} of pending.values()) {
      clearTimeout(timer);
      reject(error('CANCELLED'));
    }
    pending.clear();
  };
  const rpc = (method, params) => new Promise((resolve, reject) => {
    if (stopped) return reject(error('CANCELLED'));
    const id = String(++sequence);
    const timer = setTimeout(() => { reject(error('TIMEOUT')); close(); }, 30000);
    pending.set(id, {resolve, reject, timer});
    send({id, method, params, deadlineAt: Date.now() + 30000});
  });
  const bridge = async message => {
    try {
      if (!manifest) throw error('BLOCKED');
      let result;
      if (message.type === 'network') {
        result = await native.request({...message.request, source: manifest.key}, domains);
      } else if (message.operation === 'persist') {
        result = await native.persist(manifest.key, message.args?.data);
      } else if (message.operation === 'cookies') {
        const args = message.args?.args;
        const url = validateResource(args?.url);
        if (!inDomains(url.hostname, domains)) throw error('BLOCKED');
        result = await native.cookies(message.args?.op, {...args, source: manifest.key});
      } else {
        throw error('UNSUPPORTED');
      }
      send({id: message.id, result: result ?? null});
    } catch (err) {
      send({id: message.id, error: {code: err?.code || 'NETWORK', message: '宿主请求失败'}});
    }
  };
  child.stdin.on('error', close);
  child.on('error', close);
  child.on('exit', close);
  child.stdout.setEncoding('utf8');
  child.stdout.on('data', chunk => {
    buffer += chunk;
    if (Buffer.byteLength(buffer) > 32 * 1024 * 1024) return close();
    let index;
    while ((index = buffer.indexOf('\n')) >= 0) {
      let message;
      try { message = JSON.parse(buffer.slice(0, index)); }
      catch { return close(); }
      buffer = buffer.slice(index + 1);
      if (message.type === 'network' || message.type === 'native') {
        void bridge(message);
      } else if (pending.has(message.id)) {
        const entry = pending.get(message.id);
        pending.delete(message.id);
        clearTimeout(entry.timer);
        if (message.error) entry.reject(error(message.error.code || 'PARSE'));
        else entry.resolve(message.result);
      } else if (message.error) close();
    }
  });
  try {
    manifest = await rpc('manifest');
    // Keep the worker's declaration private and fixed for every host operation.
    domains = declaredDomains(manifest);
    const call = async (method, ...args) => {
      if (String(method).startsWith('account.')) {
        return rpc('account', {operation: method.slice(8), values: args[0] ?? {}, stateSnapshot: state});
      }
      return rpc('invoke', {method, params: {args}, expectedManifest: manifest, stateSnapshot: state});
    };
    return {manifest: structuredClone(manifest), call, close};
  } catch (err) { close(); throw err; }
}
