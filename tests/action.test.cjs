const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { test } = require('node:test');

// Compile the actual github-script body, with its injected arguments.
const yaml = readFileSync(join(__dirname, '../action.yml'), 'utf8');
const script = yaml.match(/^ {8}script: \|\r?\n((?: {10}[^\n]*\n|\r?\n)+)/m)[1];
const AsyncFunction = Object.getPrototypeOf(async () => {}).constructor;
const run = new AsyncFunction('github', 'context', 'core', 'process', 'fetch', 'setTimeout', script);

const artifact = { name: 'tools', archive_download_url: 'https://api.github.com/archive' };
const ok = { status: 200, ok: true, text: async () => 'OK' };

function harness(list, post = [ok]) {
  const calls = { list: 0, posts: [], delays: [], failures: [] };
  const context = { repo: { owner: 'owner', repo: 'repo' }, runId: 123, payload: {} };
  return {
    calls,
    run: () => run(
      {
        rest: { actions: {} },
        paginate: async () => {
          const result = list[Math.min(calls.list++, list.length - 1)];
          if (result instanceof Error) throw result;
          return result;
        }
      },
      context,
      { info() {}, setFailed: (error) => calls.failures.push(error) },
      { env: { WEBHOOK_URL: 'https://example.test/webhook', INPUT_GITHUB_TOKEN: 'token',
        ARTIFACT_NAME: 'tools', SKIP_LATEST_SYMLINK: 'false', SKIP_ZIP_EXTRACTION: 'false' } },
      async (_url, request) => {
        const result = post[Math.min(calls.posts.length, post.length - 1)];
        calls.posts.push(JSON.parse(request.body));
        if (result instanceof Error) throw result;
        return result;
      },
      (resolve, ms) => { calls.delays.push(ms); resolve(); }
    )
  };
}

test('visible artifact mirrors immediately', async () => {
  const { calls, run } = harness([[artifact]]);
  await run();
  assert.equal(calls.list, 1);
  assert.deepEqual(calls.delays, []);
  assert.deepEqual(calls.failures, []);
  assert.deepEqual(calls.posts[0].artifacts, [{ fileName: 'tools.zip', url: artifact.archive_download_url }]);
});

test('missing artifact and missing URL both retry before posting', async () => {
  const { calls, run } = harness([[], [{ name: 'tools' }], [artifact]]);
  await run();
  assert.deepEqual(calls.delays, [2000, 4000]);
  assert.deepEqual(calls.failures, []);
  assert.equal(calls.posts.length, 1);
});

test('missing artifact exhausts discovery retries without posting', async () => {
  const { calls, run } = harness([[{ ...artifact, expired: true }]]);
  await run();
  assert.equal(calls.list, 6);
  assert.deepEqual(calls.delays, [2000, 4000, 8000, 15000, 30000]);
  assert.match(calls.failures[0], /No non-expired artifact named "tools" was found in run 123/);
  assert.equal(calls.posts.length, 0);
});

test('GitHub 403 fails immediately; 429 and 5xx retry', async () => {
  const http = (status) => Object.assign(new Error(`HTTP ${status}`), { status });
  const forbidden = harness([http(403)]);
  await assert.rejects(forbidden.run(), { status: 403 });
  assert.deepEqual(forbidden.calls.delays, []);
  const transient = harness([http(429), http(502), [artifact]]);
  await transient.run();
  assert.deepEqual(transient.calls.delays, [2000, 4000]);
  assert.deepEqual(transient.calls.failures, []);
});

test('webhook retries network errors and 503 without repeating discovery', async () => {
  const reset = new TypeError('fetch failed', { cause: { code: 'ECONNRESET' } });
  const { calls, run } = harness([[artifact]], [reset, { ...ok, status: 503, ok: false }, ok]);
  await run();
  assert.deepEqual(calls.delays, [5000, 15000]);
  assert.equal(calls.list, 1);
  assert.equal(calls.posts.length, 3);
  assert.deepEqual(calls.posts[0], calls.posts[2]);
  assert.deepEqual(calls.failures, []);
});

test('webhook 500 fails without retry', async () => {
  const { calls, run } = harness([[artifact]], [{ ...ok, status: 500, ok: false }]);
  await run();
  assert.deepEqual(calls.delays, []);
  assert.match(calls.failures[0], /HTTP 500/);
});
