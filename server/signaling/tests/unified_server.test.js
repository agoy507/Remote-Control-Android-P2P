import { describe, test, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { WebSocket } from 'ws';
import { createSignalingServer } from '../src/index.js';

function wsOpen(url, headers = {}) {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(url, { headers });
    const onOpen = () => {
      cleanup();
      resolve(ws);
    };
    const onError = (err) => {
      cleanup();
      reject(err);
    };
    const onUnexpected = (_req, res) => {
      cleanup();
      let body = '';
      res.on('data', (chunk) => {
        body += chunk.toString('utf8');
      });
      res.on('end', () => {
        const err = new Error(`Unexpected HTTP ${res.statusCode}`);
        err.statusCode = res.statusCode;
        err.body = body;
        reject(err);
      });
    };
    function cleanup() {
      ws.off('open', onOpen);
      ws.off('error', onError);
      ws.off('unexpected-response', onUnexpected);
    }
    ws.on('open', onOpen);
    ws.on('error', onError);
    ws.on('unexpected-response', onUnexpected);
  });
}

function nextWsMessage(ws) {
  return new Promise((resolve, reject) => {
    const onMsg = (data) => {
      cleanup();
      resolve(Buffer.isBuffer(data) ? data.toString('utf8') : String(data));
    };
    const onClose = (code, reason) => {
      cleanup();
      reject(new Error(`WS closed (${code}): ${reason}`));
    };
    function cleanup() {
      ws.off('message', onMsg);
      ws.off('close', onClose);
    }
    ws.on('message', onMsg);
    ws.on('close', onClose);
  });
}

function waitWsClose(ws) {
  return new Promise((resolve) => {
    if (ws.readyState === WebSocket.CLOSED) {
      resolve({ code: 1005, reason: '' });
      return;
    }
    ws.once('close', (code, reasonBuf) => {
      resolve({
        code,
        reason: Buffer.isBuffer(reasonBuf) ? reasonBuf.toString('utf8') : String(reasonBuf || ''),
      });
    });
  });
}

async function startTestServer(agConfig = {}) {
  const srv = createSignalingServer({
    port: 0,
    turnSecret: 'test-turn-secret',
    turnUrls: 'turn:turn.example.com:3478?transport=udp',
    stunUrls: 'stun:stun.example.com:3478',
    heartbeatIntervalMs: 60_000,
    agRelay: {
      bridgeSecret: 'super-bridge-secret-32chars-min!!',
      defaultBridgeId: 'default',
      httpTimeoutMs: 5000,
      ...agConfig,
    },
  });
  await srv.start(0);
  const { port } = srv.server.address();
  return {
    srv,
    baseUrl: `http://127.0.0.1:${port}`,
    wsBaseUrl: `ws://127.0.0.1:${port}`,
  };
}

describe('Unified MDremote Signaling + Antigravity Relay', () => {
  let ctx;

  beforeEach(async () => {
    ctx = await startTestServer();
  });

  afterEach(async () => {
    if (ctx) {
      await ctx.srv.close();
      ctx = null;
    }
  });

  test('MDremote /health and /ws signaling continue to work without regression', async () => {
    const res = await fetch(`${ctx.baseUrl}/health`);
    assert.equal(res.status, 200);
    const body = await res.json();
    assert.equal(body.status, 'ok');
    assert.equal(body.service, 'mdremote-signaling');
    assert.equal(body.antigravityRelay.enabled, true);
    assert.equal(body.antigravityRelay.bridgesOnline, 0);

    const ws = await wsOpen(`${ctx.wsBaseUrl}/ws`);
    try {
      const pongPromise = nextWsMessage(ws);
      ws.send(JSON.stringify({ type: 'ping', ts: 42 }));
      const pong = JSON.parse(await pongPromise);
      assert.equal(pong.type, 'pong');
      assert.equal(pong.ts, 42);

      const regPromise = nextWsMessage(ws);
      ws.send(JSON.stringify({ type: 'register', deviceId: 'ABCD1234', alias: 'MyPC' }));
      const reg = JSON.parse(await regPromise);
      assert.equal(reg.type, 'registered');
      assert.equal(reg.deviceId, 'ABCD1234');
      assert.equal(Array.isArray(reg.iceServers), true);
    } finally {
      ws.close();
    }
  });

  test('Disabled relay (empty AG_BRIDGE_SECRET) returns 503 on HTTP and WS', async () => {
    const disabled = await startTestServer({ bridgeSecret: '' });
    try {
      const health = await (await fetch(`${disabled.baseUrl}/ag/health`)).json();
      assert.equal(health.enabled, false);

      const apiRes = await fetch(`${disabled.baseUrl}/ag/api/v1/status`, {
        headers: { Authorization: 'Bearer tok' },
      });
      assert.equal(apiRes.status, 503);

      await assert.rejects(
        () => wsOpen(`${disabled.wsBaseUrl}/ag/tunnel`, { 'X-Ag-Bridge-Secret': 'any' }),
        (err) => err.statusCode === 503,
      );
    } finally {
      await disabled.srv.close();
    }
  });

  test('Tunnel /ag/tunnel enforces header secret, ignores query secret, and replaces duplicate bridge', async () => {
    await assert.rejects(
      () => wsOpen(`${ctx.wsBaseUrl}/ag/tunnel`),
      (err) => err.statusCode === 401,
    );

    await assert.rejects(
      () => wsOpen(`${ctx.wsBaseUrl}/ag/tunnel?secret=super-bridge-secret-32chars-min!!`),
      (err) => err.statusCode === 401,
    );

    await assert.rejects(
      () => wsOpen(`${ctx.wsBaseUrl}/ag/tunnel`, { 'X-Ag-Bridge-Secret': 'wrong' }),
      (err) => err.statusCode === 401,
    );

    const bridge1 = await wsOpen(`${ctx.wsBaseUrl}/ag/tunnel`, {
      'X-Ag-Bridge-Secret': 'super-bridge-secret-32chars-min!!',
    });
    const closed1 = waitWsClose(bridge1);

    const statusRes = await fetch(`${ctx.baseUrl}/ag/status`, {
      headers: { 'X-Ag-Bridge-Secret': 'super-bridge-secret-32chars-min!!' },
    });
    assert.equal(statusRes.status, 200);
    const statusJson = await statusRes.json();
    assert.equal(statusJson.bridges.length, 1);

    // Connecting a second bridge with same ID replaces the first cleanly with 4002
    const bridge2 = await wsOpen(`${ctx.wsBaseUrl}/ag/tunnel`, {
      'X-Ag-Bridge-Secret': 'super-bridge-secret-32chars-min!!',
    });
    const closeInfo = await closed1;
    assert.equal(closeInfo.code, 4002);
    bridge2.close();
  });

  test('Security guards block PIN/console routes (403), missing Bearer (401), and offline bridge (502)', async () => {
    for (const blocked of [
      '/ag/api/v1/auth/pin',
      '/ag/api/v1/auth/pin/refresh',
      '/ag/api/v1/auth/../auth/pin',
      '/ag/api/v1/system/console/toggle',
    ]) {
      const r = await fetch(`${ctx.baseUrl}${blocked}`, {
        headers: { Authorization: 'Bearer mobile-tok' },
      });
      assert.equal(r.status, 403, `Expected 403 for ${blocked}`);
    }

    const noAuth = await fetch(`${ctx.baseUrl}/ag/api/v1/status`);
    assert.equal(noAuth.status, 401);

    const offline = await fetch(`${ctx.baseUrl}/ag/api/v1/status`, {
      headers: { Authorization: 'Bearer mobile-tok' },
    });
    assert.equal(offline.status, 502);
  });

  test('End-to-end HTTP JSON & binary proxying through /ag/tunnel', async () => {
    const bridgeWs = await wsOpen(`${ctx.wsBaseUrl}/ag/tunnel`, {
      'X-Ag-Bridge-Secret': 'super-bridge-secret-32chars-min!!',
    });

    const receivedFrames = [];
    bridgeWs.on('message', (raw) => {
      const frame = JSON.parse(raw.toString('utf8'));
      receivedFrames.push(frame);
      if (frame.type !== 'http_request') return;

      const reqBody = Buffer.from(frame.body_b64 || '', 'base64');
      if (frame.path === '/api/v1/prompt') {
        const parsed = JSON.parse(reqBody.toString('utf8'));
        const respBody = Buffer.from(
          JSON.stringify({ success: true, echo: parsed.prompt, query: frame.query }),
          'utf8',
        );
        bridgeWs.send(
          JSON.stringify({
            type: 'http_response',
            request_id: frame.request_id,
            status_code: 200,
            headers: { 'Content-Type': 'application/json', Connection: 'close' },
            body_b64: respBody.toString('base64'),
          }),
        );
      } else if (frame.path === '/api/v1/upload') {
        bridgeWs.send(
          JSON.stringify({
            type: 'http_response',
            request_id: frame.request_id,
            status_code: 201,
            headers: { 'Content-Type': 'application/octet-stream' },
            body_b64: reqBody.toString('base64'),
          }),
        );
      }
    });

    try {
      const promptRes = await fetch(`${ctx.baseUrl}/ag/api/v1/prompt?mode=fast`, {
        method: 'POST',
        headers: {
          Authorization: 'Bearer phone-jwt',
          'Content-Type': 'application/json',
        },
        body: JSON.stringify({ prompt: 'halo bridge' }),
      });
      assert.equal(promptRes.status, 200);
      const promptJson = await promptRes.json();
      assert.equal(promptJson.success, true);
      assert.equal(promptJson.echo, 'halo bridge');
      assert.equal(promptJson.query, 'mode=fast');

      assert.equal(receivedFrames[0].headers['x-forwarded-via'], 'antigravity-relay');
      assert.equal(receivedFrames[0].headers['x-ag-bridge-secret'], undefined);

      // Binary roundtrip verification
      const binPayload = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0xff, 0x00]);
      const binRes = await fetch(`${ctx.baseUrl}/ag/api/v1/upload`, {
        method: 'POST',
        headers: {
          Authorization: 'Bearer phone-jwt',
          'Content-Type': 'application/octet-stream',
        },
        body: binPayload,
      });
      assert.equal(binRes.status, 201);
      const binOut = Buffer.from(await binRes.arrayBuffer());
      assert.deepEqual(binOut, binPayload);
    } finally {
      bridgeWs.close();
    }
  });

  test('Pair endpoint applies per-IP rate limiting (429) on repeated 401 failures', async () => {
    const limited = await startTestServer({ pairMaxFailures: 2, pairLockoutMs: 30_000 });
    const bridgeWs = await wsOpen(`${limited.wsBaseUrl}/ag/tunnel`, {
      'X-Ag-Bridge-Secret': 'super-bridge-secret-32chars-min!!',
    });

    bridgeWs.on('message', (raw) => {
      const frame = JSON.parse(raw.toString('utf8'));
      if (frame.type !== 'http_request') return;
      const body = JSON.parse(Buffer.from(frame.body_b64 || '', 'base64').toString('utf8'));
      const ok = body.pin === '417734';
      bridgeWs.send(
        JSON.stringify({
          type: 'http_response',
          request_id: frame.request_id,
          status_code: ok ? 200 : 401,
          headers: { 'Content-Type': 'application/json' },
          body_b64: Buffer.from(JSON.stringify({ ok })).toString('base64'),
        }),
      );
    });

    try {
      const r1 = await fetch(`${limited.baseUrl}/ag/api/v1/auth/pair`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '198.51.100.77' },
        body: JSON.stringify({ pin: '000001', device_id: 'd1', device_name: 'HP' }),
      });
      assert.equal(r1.status, 401);

      const r2 = await fetch(`${limited.baseUrl}/ag/api/v1/auth/pair`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '198.51.100.77' },
        body: JSON.stringify({ pin: '000002', device_id: 'd1', device_name: 'HP' }),
      });
      assert.equal(r2.status, 401);

      const r3 = await fetch(`${limited.baseUrl}/ag/api/v1/auth/pair`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '198.51.100.77' },
        body: JSON.stringify({ pin: '417734', device_id: 'd1', device_name: 'HP' }),
      });
      assert.equal(r3.status, 429);
      assert.ok(Number(r3.headers.get('retry-after')) > 0);
    } finally {
      bridgeWs.close();
      await limited.srv.close();
    }
  });

  test('End-to-end WS events multiplexing through /ag/ws/events and clean bridge disconnect', async () => {
    const bridgeWs = await wsOpen(`${ctx.wsBaseUrl}/ag/tunnel`, {
      'X-Ag-Bridge-Secret': 'super-bridge-secret-32chars-min!!',
    });

    let capturedSessionId = null;
    bridgeWs.on('message', (raw) => {
      const frame = JSON.parse(raw.toString('utf8'));
      if (frame.type === 'ws_open') {
        capturedSessionId = frame.session_id;
        bridgeWs.send(
          JSON.stringify({
            type: 'ws_message',
            session_id: capturedSessionId,
            data: JSON.stringify({ channel: 'agent', event: 'CONNECTED' }),
          }),
        );
      } else if (frame.type === 'ws_message') {
        bridgeWs.send(
          JSON.stringify({
            type: 'ws_message',
            session_id: frame.session_id,
            data: frame.data === 'ping' ? 'pong' : `echo:${frame.data}`,
          }),
        );
      }
    });

    // Missing token is rejected
    await assert.rejects(
      () => wsOpen(`${ctx.wsBaseUrl}/ag/ws/events`),
      (err) => err.statusCode === 401,
    );

    const mobileWs = await wsOpen(`${ctx.wsBaseUrl}/ag/ws/events?token=sess-tok`);
    const welcome = JSON.parse(await nextWsMessage(mobileWs));
    assert.equal(welcome.event, 'CONNECTED');

    const pongPromise = nextWsMessage(mobileWs);
    mobileWs.send('ping');
    assert.equal(await pongPromise, 'pong');

    // Disconnecting bridge closes mobile WS cleanly with 1013
    const mobileClosed = waitWsClose(mobileWs);
    bridgeWs.close();
    const closeInfo = await mobileClosed;
    assert.equal(closeInfo.code, 1013);
  });

  test('Optional AG_RELAY_KEY and named bridge /ag/b/:id routing enforce isolation', async () => {
    const keyed = await startTestServer({ relayKey: 'mobile-gate-key' });
    const pc2Ws = await wsOpen(`${keyed.wsBaseUrl}/ag/tunnel?bridge_id=pc2`, {
      'X-Ag-Bridge-Secret': 'super-bridge-secret-32chars-min!!',
    });

    pc2Ws.on('message', (raw) => {
      const frame = JSON.parse(raw.toString('utf8'));
      if (frame.type !== 'http_request') return;
      pc2Ws.send(
        JSON.stringify({
          type: 'http_response',
          request_id: frame.request_id,
          status_code: 200,
          headers: { 'Content-Type': 'application/json' },
          body_b64: Buffer.from(JSON.stringify({ bridge: 'pc2', path: frame.path })).toString('base64'),
        }),
      );
    });

    try {
      const noKey = await fetch(`${keyed.baseUrl}/ag/b/pc2/api/v1/status`, {
        headers: { Authorization: 'Bearer tok' },
      });
      assert.equal(noKey.status, 401);

      const withKey = await fetch(`${keyed.baseUrl}/ag/b/pc2/api/v1/status`, {
        headers: {
          Authorization: 'Bearer tok',
          'X-Relay-Key': 'mobile-gate-key',
        },
      });
      assert.equal(withKey.status, 200);
      const data = await withKey.json();
      assert.equal(data.bridge, 'pc2');
      assert.equal(data.path, '/api/v1/status');
    } finally {
      pc2Ws.close();
      await keyed.srv.close();
    }
  });

  test('Pair follows the PIN across bridges and the token sticks to its bridge', async () => {
    // Fake bridge: answers pair only for its own PIN, echoes its id on
    // /api/v1/status, and answers ws_open frames on its tunnel.
    function fakeBridge(ws, bridgeId, pin) {
      ws.on('message', (raw) => {
        const frame = JSON.parse(raw.toString('utf8'));
        if (frame.type === 'ws_open') {
          ws.send(
            JSON.stringify({
              type: 'ws_message',
              session_id: frame.session_id,
              data: JSON.stringify({ bridge: bridgeId, event: 'CONNECTED' }),
            }),
          );
          return;
        }
        if (frame.type !== 'http_request') return;
        const body = frame.body_b64
          ? JSON.parse(Buffer.from(frame.body_b64, 'base64').toString('utf8'))
          : {};
        let statusCode = 200;
        let payload;
        if (frame.path === '/api/v1/auth/pair') {
          if (body.pin === pin) {
            payload = {
              success: true,
              data: { token: `tok-${bridgeId}`, token_type: 'Bearer', expires_in: 3600 },
            };
          } else {
            statusCode = 401;
            payload = { success: false, detail: 'Invalid or expired pairing PIN' };
          }
        } else {
          payload = { bridge: bridgeId, path: frame.path };
        }
        ws.send(
          JSON.stringify({
            type: 'http_response',
            request_id: frame.request_id,
            status_code: statusCode,
            headers: { 'Content-Type': 'application/json' },
            body_b64: Buffer.from(JSON.stringify(payload)).toString('base64'),
          }),
        );
      });
    }

    const bridgeDefault = await wsOpen(`${ctx.wsBaseUrl}/ag/tunnel?bridge_id=default`, {
      'X-Ag-Bridge-Secret': 'super-bridge-secret-32chars-min!!',
    });
    fakeBridge(bridgeDefault, 'default', '111111');
    const bridgePc2 = await wsOpen(`${ctx.wsBaseUrl}/ag/tunnel?bridge_id=pc2`, {
      'X-Ag-Bridge-Secret': 'super-bridge-secret-32chars-min!!',
    });
    fakeBridge(bridgePc2, 'pc2', '222222');

    try {
      // pc2's PIN pairs through the default route: fan-out must find pc2.
      const pairPc2 = await fetch(`${ctx.baseUrl}/ag/api/v1/auth/pair`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ pin: '222222', device_id: 'hp', device_name: 'HP' }),
      });
      assert.equal(pairPc2.status, 200);
      assert.equal((await pairPc2.json()).data.token, 'tok-pc2');

      // Later calls with pc2's token must keep reaching pc2, not default.
      const statusPc2 = await fetch(`${ctx.baseUrl}/ag/api/v1/status`, {
        headers: { Authorization: 'Bearer tok-pc2' },
      });
      assert.equal(statusPc2.status, 200);
      assert.equal((await statusPc2.json()).bridge, 'pc2');

      // Default bridge's own PIN still pairs to default, and its token sticks.
      const pairDefault = await fetch(`${ctx.baseUrl}/ag/api/v1/auth/pair`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ pin: '111111', device_id: 'hp', device_name: 'HP' }),
      });
      assert.equal(pairDefault.status, 200);
      assert.equal((await pairDefault.json()).data.token, 'tok-default');
      const statusDefault = await fetch(`${ctx.baseUrl}/ag/api/v1/status`, {
        headers: { Authorization: 'Bearer tok-default' },
      });
      assert.equal((await statusDefault.json()).bridge, 'default');

      // Unknown PIN is rejected by every bridge.
      const pairBad = await fetch(`${ctx.baseUrl}/ag/api/v1/auth/pair`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ pin: '999999', device_id: 'hp', device_name: 'HP' }),
      });
      assert.equal(pairBad.status, 401);

      // Mobile WS with pc2's token must open on pc2.
      const mobileWs = await wsOpen(`${ctx.wsBaseUrl}/ag/ws/events?token=tok-pc2`);
      const welcome = JSON.parse(await nextWsMessage(mobileWs));
      assert.equal(welcome.bridge, 'pc2');
      assert.equal(welcome.event, 'CONNECTED');
      mobileWs.close();
    } finally {
      bridgeDefault.close();
      bridgePc2.close();
    }
  });
});
